import struct, sys, os
sys.stdout.reconfigure(encoding='utf-8', errors='replace')

# 参数化（2026-11-29 多人抓包准备）：argv1=pcap argv2=out argv3=port；无参＝旧默认（正控可复算）
pcap = sys.argv[1] if len(sys.argv) > 1 else r'D:\断箭模组制作\断箭服务端\captures\cap.pcap'
out = sys.argv[2] if len(sys.argv) > 2 else r'D:\断箭模组制作\断箭服务端\captures\room-31085.bin'
PORT = int(sys.argv[3]) if len(sys.argv) > 3 else 31085

def blocks(data):
    off, n = 0, len(data)
    while off + 12 <= n:
        bt, bl = struct.unpack_from('<II', data, off)
        if bl < 12 or off + bl > n: break
        yield bt, data[off+8:off+bl-4]
        off += bl

def udp_from_80211(pkt):
    i = pkt.find(b'\xaa\xaa\x03\x00\x00\x00')
    if i < 0 or i + 8 > len(pkt): return None
    et = struct.unpack_from('>H', pkt, i + 6)[0]
    if et != 0x0800: return None
    ip = pkt[i+8:]
    if len(ip) < 20: return None
    vihl = ip[0]; ihl = (vihl & 0xF) * 4
    if vihl >> 4 != 4 or ip[9] != 17: return None
    if len(ip) < ihl + 8: return None
    src = '.'.join(str(b) for b in ip[12:16])
    dst = '.'.join(str(b) for b in ip[16:20])
    u = ihl
    sp, dp, ulen = struct.unpack_from('>HHH', ip, u)
    payload = ip[u+8:u+ulen]
    return src, sp, dst, dp, payload

data = open(pcap, 'rb').read()
rows = []
for bt, body in blocks(data):
    if bt != 6: continue
    iface, _, _, caplen, _ = struct.unpack_from('<IIIII', body, 0)
    pkt = body[20:20+caplen]
    r = udp_from_80211(pkt)
    if not r: continue
    src, sp, dst, dp, payload = r
    if PORT in (sp, dp):
        d = 1 if sp == PORT else 0
        rows.append((d, payload))

print('port %d packets: %d' % (PORT, len(rows)))
with open(out, 'wb') as f:
    for d, p in rows:
        f.write(struct.pack('<dHI', 0.0, len(p), d))
        f.write(p)
print('written:', out, os.path.getsize(out))