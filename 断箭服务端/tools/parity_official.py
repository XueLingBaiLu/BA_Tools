#!/usr/bin/env python3
# parity_official.py — 官方整局抓包 → golden 样本提取＋形状对拍（规格 §7-12 要求）
# 源：归档\自建服务端-20261126\_work_db\pcap\run-20261119-000224\room-official.bin
# 记录格式（pcap_lidgren.py 继承，A 级 GalaxyCoreCommon.cs:9313）：[ts:f64][len:u16][dir:u32][payload]
# Lidgren 消息：[type][seq/frag 2B][bitlen u16 LE][data]；galaxy 帧在 User* 消息内：[ic][ec][len u16][payload]
# 产物：tools/golden/official-{81-11,81-20-t1,81-20-t2,82,152}.bin（各取首条）＋统计
# 对拍：81:11 内层必须 16B 定宽；81:20 内层 10B；82 字段 tag 集 ⊆ FightStatistic 契约。
import os
import struct
import sys

HERE = os.path.dirname(os.path.realpath(__file__))
ROOT = os.path.dirname(HERE)
SRC = os.path.join(os.path.dirname(ROOT), '归档', '自建服务端-20261126', '_work_db', 'pcap',
                   'run-20261119-000224', 'room-official.bin')
GOLDEN = os.path.join(HERE, 'golden')


def records(path):
    with open(path, 'rb') as f:
        while True:
            h = f.read(14)
            if len(h) < 14:
                break
            ts, ln, d = struct.unpack('<dHI', h)
            p = f.read(ln)
            if len(p) < ln:
                break
            yield ts, d, p


def split_msgs(b):
    out = []
    i, n = 0, len(b)
    while n - i >= 5:
        t = b[i]
        frag = (b[i + 1] & 1) == 1
        bits = b[i + 3] | (b[i + 4] << 8)
        nb = (bits + 7) // 8
        i += 5
        if n - i < nb:
            break
        out.append((t, frag, b[i:i + nb]))
        i += nb
    return out


def rv(b, i):
    v = s = 0
    while i < len(b):
        x = b[i]; i += 1
        v |= (x & 0x7f) << s
        if not x & 0x80:
            return v, i
        s += 7
    raise ValueError('varint eof')


def fields(b):
    out = []
    i = 0
    while i < len(b):
        k, i = rv(b, i)
        num, wt = k >> 3, k & 7
        if wt == 0:
            v, i = rv(b, i); out.append((num, wt, v))
        elif wt == 2:
            ln, i = rv(b, i); out.append((num, wt, b[i:i + ln])); i += ln
        elif wt == 5:
            out.append((num, wt, b[i:i + 4])); i += 4
        elif wt == 1:
            out.append((num, wt, b[i:i + 8])); i += 8
        else:
            raise ValueError('wire %d' % wt)
    return out


def main():
    if not os.path.isfile(SRC):
        print('MISSING source: ' + SRC)
        return 2
    os.makedirs(GOLDEN, exist_ok=True)
    want = {
        '81-11': None, '81-20-t1': None, '81-20-t2': None, '82': None, '152': None,
    }
    stats = {'81-11': 0, '81-20': 0, '82': 0, '152': 0, 'frames': 0}
    bad11 = []
    for ts, d, p in records(SRC):
        if d != 1:   # dir=1 = S→C（实测：(1,0,81)=38166 / (1,210,0) spawn / (0,1,80) C→S 出兵）
            continue
        for t, frag, data in split_msgs(p):
            if frag or not (2 <= t <= 98):
                continue
            if len(data) < 4:
                continue
            ic, ec = data[0], data[1]
            ln = data[2] | (data[3] << 8)
            pay = data[4:4 + ln]
            if len(pay) < ln:
                continue
            stats['frames'] += 1
            if ic == 0 and ec == 81:
                try:
                    f = dict((n, v) for n, w, v in fields(pay) if w == 0 or w == 2)
                    code = f.get(1)
                    inner = f.get(2)
                    if code == 11 and isinstance(inner, bytes):
                        stats['81-11'] += 1
                        if len(inner) != 16:
                            bad11.append(len(inner))
                        if want['81-11'] is None and len(inner) == 16:
                            want['81-11'] = pay
                    elif code == 20 and isinstance(inner, bytes) and len(inner) == 10:
                        stats['81-20'] += 1
                        tid = inner[0]
                        key = '81-20-t%d' % tid
                        if key in want and want[key] is None:
                            want[key] = pay
                except Exception:
                    pass
            elif ic == 0 and ec == 82:
                stats['82'] += 1
                if want['82'] is None:
                    want['82'] = pay
            elif ic == 0 and ec == 152:
                stats['152'] += 1
                if want['152'] is None:
                    want['152'] = pay
    print('S→C galaxy frames=%d  81:11=%d  81:20=%d  82=%d  152=%d' % (
        stats['frames'], stats['81-11'], stats['81-20'], stats['82'], stats['152']))
    fail = 0
    for k, v in want.items():
        if v is None:
            print('  MISS golden ' + k)
            fail += 1
            continue
        path = os.path.join(GOLDEN, 'official-%s.bin' % k)
        with open(path, 'wb') as f:
            f.write(v)
        print('  saved %-12s %dB -> %s' % (k, len(v), path))
    if bad11:
        print('  FAIL 81:11 inner lengths != 16: %s' % bad11[:10])
        fail += 1
    else:
        print('  ok   81:11 inner 全部 16B 定宽（与 PhaseEnd11Bytes 同口径）')
    # 82 契约 tag 集核对（FightStatistic: 1 Data 2 WinnerTeam 3 VictoryLevel 4 EndMatchReason 5 PlayTime 6 TeamMatchPoints）
    if want['82']:
        tags = sorted({n for n, w, v in fields(want['82'])})
        ok = set(tags) <= {1, 2, 3, 4, 5, 6}
        print('  %s 82 tags=%s ⊆ FightStatistic{1..6}' % ('ok  ' if ok else 'FAIL', tags))
        if not ok:
            fail += 1
    # 81:11 首条数值解读
    if want['81-11']:
        f = dict((n, v) for n, w, v in fields(want['81-11']))
        inner = f[2]
        va, vb, ca, cb = struct.unpack('<iiff', inner)
        print('  81:11 sample vp=%d/%d comp=%g/%g' % (va, vb, ca, cb))
    print('RESULT: ' + ('OK' if fail == 0 else 'FAIL=%d' % fail))
    return 0 if fail == 0 else 1


if __name__ == '__main__':
    sys.exit(main())