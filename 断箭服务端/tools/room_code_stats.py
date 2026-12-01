import struct, sys, os
from collections import defaultdict
sys.path.insert(0, os.path.dirname(os.path.realpath(__file__)))
from parity_official import records, split_msgs, rv
sys.stdout.reconfigure(encoding='utf-8', errors='replace')

# 用法: room_code_stats.py <bin> [<bin>...] —— (dir,ic,ec) 分布＋209 内层码分布
# 格式钉死出处：研究-补给粘住根因.md:225 / 研究-单位卡死真因.md:233 /
#   GalaxyCoreCommon.decompiled.cs:33083-33119（FrameEntityBufferItem 255 逃逸）。
# dir: 0=C→S 1=S→C。Lidgren 用户消息过滤 2<=t<=98 继承 parity_official（已正控）。

def zig(v):
    return (v >> 1) ^ -(v & 1)

def unwrap209(pay, dir, inner):
    i = 0
    nbuf, i = rv(pay, i)
    for _ in range(nbuf):
        eid, i = rv(pay, i); eid = zig(eid)
        nitem, i = rv(pay, i)
        scope = 'room' if eid == 0 else 'ent'
        for _ in range(nitem):
            code = pay[i]; i += 1
            if code == 255:
                kind = pay[i]; i += 1
                if kind == 0:
                    code = pay[i]; i += 1
                else:
                    _, i = rv(pay, i)
                    code = 255
            ln, i = rv(pay, i)
            i += ln
            inner[(dir, scope, code)] += 1

for path in sys.argv[1:]:
    top = defaultdict(int); inner = defaultdict(int)
    for ts, d, p in records(path):
        for t, frag, data in split_msgs(p):
            if frag or not (2 <= t <= 98):
                continue
            i, n = 0, len(data)
            while n - i >= 4:
                ic, ec = data[i], data[i+1]
                if ic == 214:
                    ln = data[i+1] if d == 1 else (data[i+2] | (data[i+3] << 8))
                    off = 2 if d == 1 else 4
                    top[(d, 214, 0)] += 1
                    i += off + ln
                    continue
                ln = data[i+2] | (data[i+3] << 8)
                pay = data[i+4:i+4+ln]
                if len(pay) < ln:
                    break
                top[(d, ic, ec)] += 1
                if ic == 209:
                    try:
                        unwrap209(pay, d, inner)
                    except Exception:
                        top[(d, 209, -1)] += 1   # 解析失败计数（能红）
                i += 4 + ln
    print('== %s' % os.path.basename(path))
    print(' top (dir,ic,ec):')
    for k, v in sorted(top.items(), key=lambda kv: -kv[1]):
        print('   %s %5d' % (k, v))
    print(' 209 inner (dir,scope,code):')
    for k, v in sorted(inner.items(), key=lambda kv: -kv[1]):
        print('   %s %5d' % (k, v))