import sys, struct, collections
sys.stdout.reconfigure(encoding='utf-8', errors='replace')
sys.path.insert(0, r'D:\断箭模组制作\断箭服务端\tools')
import parity_official as po
SRC = r'D:\断箭模组制作\断箭服务端\captures\room-31085.bin'

def gf(data):
    out = []; i = 0
    while i + 4 <= len(data):
        ic, ec = data[i], data[i+1]; ln = data[i+2] | (data[i+3] << 8)
        if i + 4 + ln > len(data): break
        out.append((ic, ec, data[i+4:i+4+ln])); i += 4 + ln
    return out

# 214 transform 帧统计 + 解析 Frame 里的实体位置
cnt = collections.Counter()
samples = []
def parse_frame(b):
    # Frame: FrameId(uint) ServerTimeMs(uint) 然后 Entities 列表（GalaxyMessage 位级）
    try:
        fid = struct.unpack_from('<I', b, 0)[0]
        stms = struct.unpack_from('<I', b, 4)[0]
        return fid, stms, b[8:]
    except: return None

for ts, d, p in po.records(SRC):
    for t, frag, data in po.split_msgs(p):
        if frag or not (2 <= t <= 98): continue
        for ic, ec, pay in gf(data):
            if ic == 214:
                cnt[d] += 1
                if len(samples) < 6:
                    samples.append((d, pay[:40].hex()))
print('official 214 transform 帧: c2s=%d s2c=%d' % (cnt[0], cnt[1]))
for d, h in samples: print('  dir=%d %s' % (d, h))