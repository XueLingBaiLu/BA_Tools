import struct, sys, os
from collections import defaultdict
sys.stdout.reconfigure(encoding='utf-8', errors='replace')

# 用法: pcap_stats.py <pcap> [gameport] —— 组成 breakdown（回答「抓包为什么大」）
pcap = sys.argv[1]
GAME = int(sys.argv[2]) if len(sys.argv) > 2 else 0

def blocks(data):
    off, n = 0, len(data)
    while off + 12 <= n:
        bt, bl = struct.unpack_from('<II', data, off)
        if bl < 12 or off + bl > n: break
        yield bt, data[off+8:off+bl-4]
        off += bl

buckets = defaultdict(lambda: [0, 0])   # name -> [count, caplen_bytes]
ends = defaultdict(int)                # (proto,src,sp,dst,dp) -> payload bytes
game_payload = 0

data = open(pcap, 'rb').read()
for bt, body in blocks(data):
    if bt != 6: continue
    iface, _, _, caplen, _ = struct.unpack_from('<IIIII', body, 0)
    pkt = body[20:20+caplen]
    i = pkt.find(b'\xaa\xaa\x03\x00\x00\x00')
    if i < 0 or i + 8 > len(pkt):
        b = 'non-IP/802.11管理帧等'
    else:
        et = struct.unpack_from('>H', pkt, i + 6)[0]
        if et == 0x86DD and len(pkt) >= i + 8 + 40:
            ip6 = pkt[i+8:]
            nh = ip6[6]
            s6 = ':'.join('%x' % x for x in struct.unpack_from('>8H', ip6, 8))
            d6 = ':'.join('%x' % x for x in struct.unpack_from('>8H', ip6, 24))
            if nh in (17, 6) and len(ip6) >= 44:
                sp, dp = struct.unpack_from('>HH', ip6, 40)
                ends[('IPv6-' + ('UDP' if nh == 17 else 'TCP'), s6, sp, d6, dp)] += caplen
            b = 'IPv6'
        elif et != 0x0800:
            b = '非IPv4 et=0x%04X' % et
        else:
            ip = pkt[i+8:]
            if len(ip) < 20:
                b = '残包'
            else:
                ihl = (ip[0] & 0xF) * 4
                proto = ip[9]
                src = '.'.join(str(x) for x in ip[12:16]); dst = '.'.join(str(x) for x in ip[16:20])
                if proto == 17 and len(ip) >= ihl + 8:
                    sp, dp, ulen = struct.unpack_from('>HHH', ip, ihl)
                    pay = ulen - 8
                    if GAME and GAME in (sp, dp):
                        b = '游戏UDP(port %d)' % GAME
                        game_payload += pay
                    else:
                        b = '其他UDP'
                    ends[('UDP', src, sp, dst, dp)] += pay
                elif proto == 6 and len(ip) >= ihl + 20:
                    sp, dp = struct.unpack_from('>HH', ip, ihl)
                    b = 'TCP'
                    ends[('TCP', src, sp, dst, dp)] += max(0, caplen - ihl - 20)
                else:
                    b = '其他IP'
    buckets[b][0] += 1
    buckets[b][1] += caplen

tot_c = sum(v[0] for v in buckets.values()); tot_b = sum(v[1] for v in buckets.values())
print('file: %s  (%.1f MB)' % (os.path.basename(pcap), os.path.getsize(pcap)/1e6))
print('packets: %d  captured frame bytes: %.1f MB' % (tot_c, tot_b/1e6))
for k, (c, bb) in sorted(buckets.items(), key=lambda kv: -kv[1][1]):
    print('  %-28s %8d pkts  %8.1f MB  (%4.1f%%)' % (k, c, bb/1e6, 100*bb/tot_b))
if GAME: print('game UDP payload only: %.1f MB' % (game_payload/1e6))
print('top endpoints by payload bytes:')
for (pr, s, sp, d, dp), v in sorted(ends.items(), key=lambda kv: -kv[1])[:10]:
    print('  %s %s:%d -> %s:%d  %.1f MB' % (pr, s, sp, d, dp, v/1e6))