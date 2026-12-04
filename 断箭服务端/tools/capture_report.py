#!/usr/bin/env python3
r'''capture_report.py —— 把 udp_proxy.py 写出的 jsonl 变成可读的房间层/大厅层读数。

为什么单独一个工具：抓回来的原始文件一行一个数据报（hex），没有这个工具就只能"看着有个文件"。
本工具只做**不猜**的三件事：
  1) 码表：按 (方向, internalCode, externalCode) 统计次数与时间跨度；
  2) 时间线：按到达顺序列出每个数据报里有哪几帧（多帧数据报逐帧给）；
  3) 十六进制：把某个码的载荷原样打出来（含一个粗解 150 RoomCreation）。

用法：
  python tools\capture_report.py codes    <jsonl> [--top 60]
  python tools\capture_report.py timeline <jsonl> [--code 0.28] [--limit 80]
  python tools\capture_report.py hex      <jsonl> [--code 0.150] [--limit 10]
'''
import json
import sys
import collections
import datetime


def rows(path):
    with open(path, encoding='utf-8') as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            yield json.loads(line)


def split_frames(raw):
    '''Lidgren 数据报切帧：type(1) flags(1) seq(1) bitsLo(1) bitsHi(1) + payload[nbits/8]。'''
    i, n, out = 0, len(raw), []
    while n - i >= 5:
        bits = raw[i + 3] | (raw[i + 4] << 8)
        nb = (bits + 7) // 8
        if nb <= 0 or i + 5 + nb > n:
            break
        pl = raw[i + 5:i + 5 + nb]
        if len(pl) >= 4:
            out.append([pl[0], pl[1], pl[2] | (pl[3] << 8)])
        i += 5 + nb
    return out


def frames_of(r):
    '''优先用 fr（新口径，多帧也给）；其次 codes；老文件只有 hex ⇒ 现切帧。'''
    fr = r.get('fr')
    if fr:
        return fr
    if r.get('codes'):
        return [r['codes'] + [r.get('plen')]]
    hx = r.get('hex')
    if hx:
        return split_frames(bytes.fromhex(hx))
    return []


def ms_of(r):
    return r.get('t', 0)


def fmt_t(t_ms, t0):
    return '%8.3f' % ((t_ms - t0) / 1000.0)


def cmd_codes(path, top):
    t0 = None
    t1 = None
    agg = collections.Counter()
    first = {}
    last = {}
    n = 0
    bytes_by_dir = collections.Counter()
    for r in rows(path):
        n += 1
        t = ms_of(r)
        if t0 is None or t < t0:
            t0 = t
        if t1 is None or t > t1:
            t1 = t
        bytes_by_dir[r['dir']] += r.get('len', 0)
        for fr in frames_of(r):
            ic, ec = fr[0], fr[1]
            key = (r['dir'], ic, ec)
            agg[key] += 1
            first.setdefault(key, t)
            last[key] = t
    if t0 is None:
        print('空文件')
        return 1
    print('数据报 %d 个  跨度 %.1f s  c2s=%.1f KB s2c=%.1f KB'
          % (n, (t1 - t0) / 1000.0, bytes_by_dir['c2s'] / 1024.0, bytes_by_dir['s2c'] / 1024.0))
    print('%-6s %-5s %-5s %8s  %10s  %s' % ('dir', 'ic', 'ec', 'count', '首帧(s)', '最后(s)'))
    for (d, ic, ec), c in agg.most_common(top):
        print('%-6s %-5d %-5d %8d  %10.3f  %.3f'
              % (d, ic, ec, c, (first[(d, ic, ec)] - t0) / 1000.0, (last[(d, ic, ec)] - t0) / 1000.0))
    return 0


def _match(r, want):
    if not want:
        return True
    for fr in frames_of(r):
        if (fr[0], fr[1]) == want:
            return True
    return False


def cmd_timeline(path, code, limit):
    t0 = None
    shown = 0
    for r in rows(path):
        t = ms_of(r)
        if t0 is None:
            t0 = t
        if not _match(r, code):
            continue
        fr = ['%d.%d' % (f[0], f[1]) for f in frames_of(r)]
        print('%s %-4s len=%-5d fr=[%s] %s'
              % (fmt_t(t, t0), r['dir'], r.get('len', 0), ','.join(fr), r.get('hex', '')[:96]))
        shown += 1
        if limit and shown >= limit:
            break
    return 0


def _parse150(body):
    if not body:
        return None
    n = body[0]
    if n == 0 or len(body) < 1 + n + 12:
        return None
    try:
        host = body[1:1 + n].decode('ascii')
    except UnicodeDecodeError:
        return None
    port = int.from_bytes(body[1 + n:5 + n], 'little', signed=True)
    proxy = int.from_bytes(body[5 + n:9 + n], 'little', signed=True)
    inst = int.from_bytes(body[9 + n:13 + n], 'little', signed=True)
    return host, port, proxy, inst


def cmd_hex(path, code, limit):
    shown = 0
    for r in rows(path):
        if not _match(r, code):
            continue
        print('--- %s t=%s len=%d' % (r['dir'], datetime.datetime.fromtimestamp(ms_of(r) / 1000.0).strftime('%H:%M:%S.%f')[:-3], r.get('len', 0)))
        print('  raw : ' + r.get('hex', ''))
        if code == (0, 150):
            # 粗解 150：帧 4B 头之后的 BitGalaxy 载荷
            raw = bytes.fromhex(r.get('hex', ''))
            if len(raw) >= 9:
                bits = raw[3] | (raw[4] << 8)
                pl = raw[5:5 + (bits + 7) // 8]
                if len(pl) >= 5 and pl[0] == 0 and pl[1] == 150:
                    body = pl[4:]
                    got = _parse150(body)
                    print('  150 : %r' % (got,))
        shown += 1
        if limit and shown >= limit:
            break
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

    if cmd == 'codes':
        return cmd_codes(path, int(opt('--top', 60)))
    if cmd == 'timeline':
        c = opt('--code')
        want = tuple(int(x) for x in c.split('.')) if c else None
        return cmd_timeline(path, want, int(opt('--limit', 80)))
    if cmd == 'hex':
        c = opt('--code', '0.150')
        want = tuple(int(x) for x in c.split('.'))
        return cmd_hex(path, want, int(opt('--limit', 10)))
    print(__doc__)
    return 1


if __name__ == '__main__':
    sys.exit(main())
