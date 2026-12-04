#!/usr/bin/env python3
r'''capture_decode.py —— 把 udp_proxy.py 抓到的官方 jsonl 按「路由码 + 消息码 + protobuf 字段」落成人能读的表。

口径（全部有源码出处，不是猜）：
  Lidgren 头 5B：type(1) seq(uint16 LE, bit0=fragFlag) bitLength(uint16 LE, 单位 bit)
      出处 GalaxyCoreCommon.cs:9313-9348 Encode()
  type>=128 是系统帧（129 Ping / 130 Pong / 131 Connect / 132 ConnectResponse /
      133 ConnectionEstablished / 134 Acknowledge / 135 Disconnect / 144 Diagnostic）
  type<128 是应用帧：internalCode(1) + externalCode(1) + length(uint16 LE) + 载荷
      出处 GalaxyCoreServer.cs:14118-14122
  应用码 = ec if ec != 0 else ic（_work_db/proto_recon/protocol.json 的 app_code_rule）
  internalCode = 路由码（src/BaProto/Generated/MsgCodes.g.cs 的 InternalCodes）
  消息码 = 业务码（同文件 MsgCodes）；消息体按 Contracts.g.cs 的 ProtoMember 编号解 protobuf

用法：
  python tools\capture_decode.py timeline <jsonl> [--limit N] [--code C]
  python tools\capture_decode.py decode   <jsonl> --code 202 [--limit 3]
  python tools\capture_decode.py timers   <jsonl> [--from 秒] [--to 秒] [--id N]
  python tools\capture_decode.py stats    <jsonl>
'''
import json
import os
import re
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
MSGCODES = os.path.join(ROOT, 'src', 'BaProto', 'Generated', 'MsgCodes.g.cs')
CONTRACTS = os.path.join(ROOT, 'src', 'BaProto', 'Generated', 'Contracts.g.cs')

SYS_TYPES = {129: 'Ping', 130: 'Pong', 131: 'Connect', 132: 'ConnectResponse',
             133: 'ConnectionEstablished', 134: 'Acknowledge', 135: 'Disconnect', 144: 'Diagnostic'}

# 消息码 -> Contracts.g.cs 里的类名（能解 protobuf 的才列）
CODE_CLASS = {17: 'LobbyRequiredDLC', 20: 'ClientInfo', 21: 'LobbyTeamCountriesFilter',
              27: 'LobbyOptions', 28: 'ScenarioMeta', 70: 'ClientShortDeck', 202: 'LobbyState'}


def load_codes():
    src = open(MSGCODES, encoding='utf-8-sig').read()
    msg, internal = {}, {}
    cur = None
    for line in src.splitlines():
        m = re.match(r'public static class (\w+)', line.strip())
        if m:
            cur = m.group(1)
            continue
        m = re.match(r'public const byte (\w+) = (\d+);', line.strip())
        if m and cur:
            (msg if cur == 'MsgCodes' else internal)[int(m.group(2))] = m.group(1)
    return msg, internal


def load_contracts():
    src = open(CONTRACTS, encoding='utf-8-sig').read()
    out = {}
    for m in re.finditer(r'public class (\w+)[^{]*\{(.*?)\n    \}', src, re.S):
        name, body = m.group(1), m.group(2)
        fields = {}
        for fm in re.finditer(r'\[ProtoMember\((\d+)[^\]]*\)\]\s*\n\s*public\s+([^;\n]+?)\s+(\w+)\s*[;\{]', body):
            fields[int(fm.group(1))] = (fm.group(2).strip(), fm.group(3))
        if fields:
            out[name] = fields
    return out


def read_varint(b, i):
    shift = 0
    val = 0
    while i < len(b):
        byte = b[i]
        i += 1
        val |= (byte & 0x7F) << shift
        if not (byte & 0x80):
            return val, i
        shift += 7
        if shift > 63:
            break
    raise ValueError('varint 溢出')


def parse_proto(b):
    '''极简 protobuf：返回 {field: [value,...]}；值类型 = int / bytes。'''
    out = {}
    i = 0
    while i < len(b):
        key, i = read_varint(b, i)
        field, wire = key >> 3, key & 7
        if wire == 0:
            v, i = read_varint(b, i)
        elif wire == 1:
            v = b[i:i + 8]
            i += 8
        elif wire == 2:
            ln, i = read_varint(b, i)
            v = b[i:i + ln]
            i += ln
        elif wire == 5:
            v = b[i:i + 4]
            i += 4
        else:
            raise ValueError('wire=%d' % wire)
        out.setdefault(field, []).append(v)
    return out


def fmt_proto(d, cls, contracts, depth=0):
    '''按类字段名把 parse_proto 结果排成人话。'''
    pm = contracts.get(cls) or {}
    lines = []
    for f in sorted(d):
        typ, name = pm.get(f, ('?', 'field%d' % f))
        vals = d[f]
        for v in vals:
            if isinstance(v, bytes):
                # 能当 UTF-8 文本就给文本，否则给 hex
                try:
                    s = v.decode('utf-8')
                    show = repr(s) if all(32 <= ord(c) < 127 or c in '\r\n\t' for c in s) else v.hex()
                except UnicodeDecodeError:
                    # 可能是嵌套消息：试解一层
                    try:
                        nested = parse_proto(v)
                        show = '{' + ', '.join('%d=%s' % (k, x) for k, x in nested.items()) + '}'
                    except Exception:
                        show = v.hex()
            else:
                show = str(v)
            lines.append('%s%s(%d) = %s' % ('  ' * depth, name, f, show))
    return lines


def iter_frames(path):
    '''逐行读 jsonl，切出每一帧。yield (t, dir, kind, payload, meta)。'''
    with open(path, encoding='utf-8') as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            r = json.loads(line)
            raw = bytes.fromhex(r['hex'])
            t, d = r.get('t', 0), r['dir']
            i, n = 0, len(raw)
            while n - i >= 5:
                typ = raw[i]
                seq = raw[i + 1] | (raw[i + 2] << 8)
                frag = bool(seq & 1)
                bits = raw[i + 3] | (raw[i + 4] << 8)
                nb = (bits + 7) // 8
                if nb <= 0 or i + 5 + nb > n:
                    break
                data = raw[i + 5:i + 5 + nb]
                if frag:
                    yield t, d, 'FRAG', data, {'type': typ}
                    i += 5 + nb
                    continue
                if typ >= 128:
                    yield t, d, 'SYS', data, {'type': typ, 'sys': SYS_TYPES.get(typ, '?')}
                    i += 5 + nb
                    continue
                if len(data) < 4:
                    yield t, d, 'SHORT', data, {'type': typ}
                    i += 5 + nb
                    continue
                ic, ec, ln = data[0], data[1], data[2] | (data[3] << 8)
                if ln <= len(data) - 4:
                    yield t, d, 'APP', data[4:4 + ln], {'type': typ, 'ic': ic, 'ec': ec, 'len': ln}
                    i += 5 + 4 + ln
                else:
                    # 应用层分块：ic/ec/totalLen + 14B id + u32 块号
                    yield t, d, 'CHUNK', data[4:], {'type': typ, 'ic': ic, 'ec': ec, 'len': ln}
                    i += 5 + nb


def code_of(meta):
    '''app_code_rule（protocol.json）：只有 ic∈{0,1} 才有应用码语义，code = ec。
       ic=2 是 entity 作用域；ic>=199 是框架内部码（见 InternalCodes）。'''
    if meta.get('ic') in (0, 1):
        return meta.get('ec')
    return None


def label_of(meta, msg, internal):
    '''一行里该显示什么：应用帧给消息名，内部帧给内部码名。'''
    c = code_of(meta)
    if c is not None:
        return '%s(%d)' % (msg.get(c, '?'), c)
    ic = meta.get('ic')
    return '%s(%d)' % (internal.get(ic, '?'), ic)


def cmd_stats(path):
    msg, internal = load_codes()
    agg = {}
    kinds = {}
    for t, d, kind, pl, meta in iter_frames(path):
        kinds[kind] = kinds.get(kind, 0) + 1
        if kind == 'APP':
            key = (d, meta['ic'], meta['ec'], label_of(meta, msg, internal))
            agg[key] = agg.get(key, 0) + 1
    print('帧类型:', kinds)
    print('%-4s %-5s %-5s %-34s %s' % ('dir', 'ic', 'ec', '帧名', '次数'))
    for (d, ic, ec, name), n in sorted(agg.items(), key=lambda kv: -kv[1]):
        print('%-4s %-5d %-5d %-34s %d' % (d, ic, ec, name, n))
    return 0


def cmd_timeline(path, limit, only):
    msg, internal = load_codes()
    t0 = None
    shown = 0
    for t, d, kind, pl, meta in iter_frames(path):
        if t0 is None:
            t0 = t
        if kind != 'APP':
            continue
        c = code_of(meta)
        if only is not None and c != only:
            continue
        print('%8.3fs %-4s %-30s ic=%-3d ec=%-3d len=%-5d %s'
              % ((t - t0) / 1000.0, d, label_of(meta, msg, internal), meta['ic'], meta['ec'], len(pl), pl[:40].hex()))
        shown += 1
        if limit and shown >= limit:
            break
    return 0


def guess_class(nested, contracts):
    '''按字段号集合猜嵌套消息属于哪个契约类：命中 ≥3 个字段号且覆盖率最高者胜。'''
    keys = set(nested)
    if not keys:
        return None
    best, best_score = None, 0.0
    for name, pm in contracts.items():
        known = set(pm)
        hit = len(keys & known)
        if hit < 3:
            continue
        score = hit / float(len(keys))
        if score > best_score:
            best, best_score = name, score
    return best


def render(nested, contracts, lines, depth, cls=None, max_depth=4):
    pm = contracts.get(cls) or {}
    pad = '  ' * depth
    if cls:
        lines.append('%s<%s>' % (pad, cls))
    for f in sorted(nested):
        typ, name = pm.get(f, ('?', 'f%d' % f))
        for v in nested[f]:
            if isinstance(v, bytes):
                try:
                    txt = v.decode('utf-8')
                    printable = all(32 <= ord(c) < 127 or c in '\r\n\t' for c in txt) and txt.strip()
                except UnicodeDecodeError:
                    txt, printable = None, False
                if printable:
                    lines.append('%s  %s(%d) = %r' % (pad, name, f, txt))
                    continue
                if depth < max_depth:
                    try:
                        sub = parse_proto(v)
                    except Exception:
                        sub = None
                    if sub:
                        subcls = guess_class(sub, contracts)
                        render(sub, contracts, lines, depth + 1, subcls, max_depth)
                        continue
                lines.append('%s  %s(%d) = bytes[%d] %s' % (pad, name, f, len(v), v[:24].hex()))
            else:
                lines.append('%s  %s(%d) = %d' % (pad, name, f, v))


def cmd_decode(path, code, limit):
    contracts = load_contracts()
    msg, internal = load_codes()
    # code >= 199 当内部/路由码用（202=enterInInstance 带 LobbyState 就是这种）；否则当应用码
    internal_mode = code >= 199
    cls = CODE_CLASS.get(code)          # 202 外层不是 LobbyState（在 1 号字段里），交给递归猜类
    t0 = None
    shown = 0
    for t, d, kind, pl, meta in iter_frames(path):
        if t0 is None:
            t0 = t
        if kind != 'APP':
            continue
        hit = (meta.get('ic') == code) if internal_mode else (code_of(meta) == code)
        if not hit:
            continue
        print('--- %8.3fs %s %-30s len=%d ic=%d ec=%d %s'
              % ((t - t0) / 1000.0, d, label_of(meta, msg, internal), len(pl), meta['ic'], meta['ec'], pl[:32].hex()))
        if cls:
            try:
                lines = []
                render(parse_proto(pl), contracts, lines, 0, cls)
                print('\n'.join(lines))
            except Exception as e:
                print('   protobuf 解析失败: %s  raw=%s' % (e, pl.hex()))
        else:
            try:
                lines = []
                top = parse_proto(pl)
                render(top, contracts, lines, 0, guess_class(top, contracts))
                print('\n'.join(lines))
            except Exception as e:
                print('   (无契约/解析失败: %s) raw=%s' % (e, pl.hex()))
        shown += 1
        if limit and shown >= limit:
            break
    return 0


def cmd_timers(path, lo=0.0, hi=1e9, only=None):
    '''专解 81 计时器帧：08 14 12 0a <timerId> <f32 sec> <freeze> 00 00 00 00。
    ⚠ 外层 08 14 是包装固定值（**不是** timer id）；id 在第 5 字节。这是 2026-12-04 踩过的坑：
    场景房“timer id=20 从 180 递减”是误读，真实为 id=10（准备/等加载计时器）+ 结束时 id=1（本局时钟）。'''
    frames = list(iter_frames(path))
    if not frames:
        print('空抓包')
        return 1
    t0 = frames[0][0]
    rows = []
    for t, d, kind, pl, meta in frames:
        r = (t - t0) / 1000.0
        if kind != 'APP' or code_of(meta) != 81 or not (lo <= r <= hi):
            continue
        if len(pl) >= 14 and pl[0] == 0x08 and pl[1] == 0x14 and pl[2] == 0x12 and pl[3] == 0x0a:
            tid, sec, frz = pl[4], struct.unpack('<f', pl[5:9])[0], pl[9]
            if only is not None and tid != only:
                continue
            rows.append((r, d, tid, sec, frz))
            print('%8.3fs %-4s timer id=%-3d sec=%10.3f freeze=%d' % (r, d, tid, sec, frz))
        else:
            print('%8.3fs %-4s (非计时器 81) len=%d %s' % (r, d, len(pl), pl.hex()))
    print('--- timer 帧 %d 条' % len(rows))
    agg = {}
    for r, d, tid, sec, frz in rows:
        agg.setdefault((d, tid), []).append((r, sec))
    for (d, tid), v in sorted(agg.items()):
        print('%s id=%-3d n=%-4d 首帧 %.3fs sec=%.3f → 末帧 %.3fs sec=%.3f'
              % (d, tid, len(v), v[0][0], v[0][1], v[-1][0], v[-1][1]))
    return 0


def main():
    if len(sys.argv) < 3:
        print(__doc__)
        return 1
    cmd, path = sys.argv[1], sys.argv[2]
    args = sys.argv[3:]

    def opt(name, default=None):
        if name in args:
            return args[args.index(name) + 1]
        return default

    if cmd == 'stats':
        return cmd_stats(path)
    if cmd == 'timeline':
        c = opt('--code')
        return cmd_timeline(path, int(opt('--limit', 0)) if opt('--limit') else 0, int(c) if c else None)
    if cmd == 'timers':
        c = opt('--id')
        return cmd_timers(path,
                          float(opt('--from', 0.0)), float(opt('--to', 1e9)),
                          int(c) if c else None)
    if cmd == 'decode':
        c = opt('--code')
        if not c:
            print('需要 --code')
            return 1
        return cmd_decode(path, int(c), int(opt('--limit', 0)) if opt('--limit') else 0)
    print(__doc__)
    return 1


if __name__ == '__main__':
    sys.exit(main())
