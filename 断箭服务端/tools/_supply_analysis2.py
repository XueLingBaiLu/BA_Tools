import sys, os, struct, collections
sys.stdout.reconfigure(encoding='utf-8', errors='replace')
sys.path.insert(0, r'D:\断箭模组制作\断箭服务端\tools')
import parity_official as po

SRC = r'D:\断箭模组制作\断箭服务端\captures\room-31085.bin'

def galaxy_frames(data):
    out = []; i = 0
    while i + 4 <= len(data):
        ic, ec = data[i], data[i+1]
        ln = data[i+2] | (data[i+3] << 8)
        if i + 4 + ln > len(data): break
        out.append((ic, ec, data[i+4:i+4+ln]))
        i += 4 + ln
    return out

def parse210(b):
    try:
        mask, i = po.rv(b, 0)
        out = {}
        order = [(0,'str'),(1,'zz'),(2,'zz'),(3,'zz'),(4,'bytes'),(5,'vec3'),(6,'quat'),(7,'bytes'),(8,'zz'),(9,'vec3'),(10,'var')]
        for bit, kind in order:
            if not (mask & (1 << bit)): continue
            if kind == 'str':
                i = (i+7)//8*8; l, i = po.rv(b, i); out[bit] = b[i:i+l]; i += l
            elif kind == 'bytes':
                i = (i+7)//8*8; l, i = po.rv(b, i); out[bit] = b[i:i+l]; i += l
            elif kind == 'zz':
                v, i = po.rv(b, i); out[bit] = (v >> 1) ^ -(v & 1)
            elif kind == 'var':
                v, i = po.rv(b, i); out[bit] = v
            elif kind == 'vec3':
                i = (i+7)//8*8; out[bit] = struct.unpack('<fff', b[i:i+12]); i += 12
            elif kind == 'quat':
                i = (i+7)//8*8; out[bit] = struct.unpack('<ffff', b[i:i+16]); i += 16
        return out
    except: return {}

supply_spawn = []
entity_codes = collections.Counter()
supply_msgs = []   # (dir, ec, hex)
var_frames = []    # s2c 221
ic_counter = collections.Counter()

for ts, d, p in po.records(SRC):
    for t, frag, data in po.split_msgs(p):
        if frag or not (2 <= t <= 98): continue
        for ic, ec, pay in galaxy_frames(data):
            ic_counter[(d, ic)] += 1
            if ic == 210:
                o = parse210(pay)
                nm = o.get(0, b'').decode('utf-8', 'replace')
                if nm == 'Supply':
                    supply_spawn.append((d, o, pay.hex()))
            if ic == 2:
                entity_codes[(d, ec)] += 1
                if ec in (1, 4, 5, 20, 30):
                    supply_msgs.append((d, ec, pay.hex()))
            if ic == 221 and d == 1:
                var_frames.append(pay.hex())

print('=== Supply spawn (210 name=Supply):', len(supply_spawn))
for d, o, h in supply_spawn[:6]:
    print('  dir=%d NetID=%s Owner=%s Data=%s' % (d, o.get(2), o.get(3), (o.get(4, b'').hex()[:60])))
print('=== 实体码 (dir,ec) internal=2 ===')
for k, v in entity_codes.most_common(20): print('  ', k, v)
print('=== 补给实体消息 (1/4/5/20/30):', len(supply_msgs))
for d, ec, h in supply_msgs[:12]: print('  dir=%d code=%d %s' % (d, ec, h[:50]))
print('=== s2c 221 var帧:', len(var_frames))
for h in var_frames[:6]: print('  ', h[:60])