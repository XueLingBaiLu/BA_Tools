import sys, struct, collections
sys.stdout.reconfigure(encoding='utf-8', errors='replace')
sys.path.insert(0, r'D:\断箭模组制作\断箭服务端\tools')
import parity_official as po
SRC = r'D:\断箭模组制作\断箭服务端\captures\room-31085.bin'

def rv(b, i):
    v = s = 0
    while i < len(b):
        x = b[i]; i += 1; v |= (x & 0x7f) << s
        if not x & 0x80: return v, i
        s += 7
    raise ValueError

def parse_galaxy(b):
    mask, i = rv(b, 0)
    out = {'mask': mask}
    order = [(0,'str'),(1,'zz'),(2,'zz'),(3,'zz'),(4,'bytes'),(5,'vec3'),(6,'quat'),(7,'bytes'),(8,'zz'),(9,'vec3'),(10,'var')]
    for bit, kind in order:
        if not (mask & (1 << bit)): continue
        # 2026-11-30 修：字段紧排无 8 字节对齐（hex 手核 len 逐位吻合）；旧 (i+7)//8*8 会跳字节
        if kind in ('str','bytes'):
            l, i = rv(b, i); out[bit] = b[i:i+l]; i += l
        elif kind == 'zz':
            v, i = rv(b, i); out[bit] = (v >> 1) ^ -(v & 1)
        elif kind == 'var':
            v, i = rv(b, i); out[bit] = v
        elif kind == 'vec3':
            out[bit] = struct.unpack('<fff', b[i:i+12]); i += 12
        elif kind == 'quat':
            out[bit] = struct.unpack('<ffff', b[i:i+16]); i += 16
    return out

def pb_fields(b):
    out = {}; i = 0
    while i < len(b):
        k, i = rv(b, i); n, w = k >> 3, k & 7
        if w == 0: v, i = rv(b, i); out[n] = v
        elif w == 2: l, i = rv(b, i); out[n] = b[i:i+l]; i += l
        elif w == 5: out[n] = struct.unpack('<f', b[i:i+4])[0]; i += 4
        elif w == 1: out[n] = b[i:i+8]; i += 8
        else: break
    return out

supply_netids = set()
spawns = []
for ts, d, p in po.records(SRC):
    for t, frag, data in po.split_msgs(p):
        if frag or not (2 <= t <= 98): continue
        # 找 d2 00 frame 含 Supply
        i = 0
        while i + 4 <= len(data):
            ic, ec = data[i], data[i+1]
            ln = data[i+2] | (data[i+3] << 8)
            if i + 4 + ln > len(data): break
            pay = data[i+4:i+4+ln]
            if ic == 210 and b'\x06Supply' in pay[:12]:
                o = parse_galaxy(pay)
                data_f = o.get(4, b'')
                f = pb_fields(data_f)
                spawns.append((d, o.get(2), o.get(3), f))
                if d == 1 and o.get(2): supply_netids.add(o.get(2))
            i += 4 + ln

print('=== Supply spawn 解析 ===')
for d, netid, owner, f in spawns:
    print('dir=%d NetID=%s Owner=%s SupplyInitData=%s' % (d, netid, owner, f))
print('supply NetIDs (s2c):', supply_netids)

# var3 推送：s2c 221 GalaxyVarsFrame 含 supply NetID
print('=== s2c 221 var帧（前若干，找 supply NetID） ===')
cnt = 0
for ts, d, p in po.records(SRC):
    if d != 1: continue
    for t, frag, data in po.split_msgs(p):
        if frag or not (2 <= t <= 98): continue
        i = 0
        while i + 4 <= len(data):
            ic, ec = data[i], data[i+1]; ln = data[i+2] | (data[i+3] << 8)
            if i + 4 + ln > len(data): break
            pay = data[i+4:i+4+ln]
            if ic == 221 and cnt < 8:
                print('  221:', pay[:50].hex()); cnt += 1
            i += 4 + ln