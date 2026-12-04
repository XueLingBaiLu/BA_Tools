#!/usr/bin/env python3
r'''udp_proxy.py —— 透明 UDP 中继 + 双向报文记录（抓官方 UDP 业务层：大厅层/房间层）。

为什么不用 pktmon/Wireshark：本机 `pktmon filter list` → "无法与 PktMon 驱动程序通信。
拒绝访问。"（exit=5，实测 2026-12-04），而这条路**不需要管理员**，拿到的还是按帧切好的
code+payload，不是原始 pcap。

链路（配 BaGate --capture-official 用）：
  客户端 --REST--> BaGate --转发--> 官方 api
  BaGate 把官方 /lobby/getServer 的 p/n 改指 127.0.0.1:30300，真实 ip:port 写 --udp-target-file
  客户端 --UDP--> 30300 大厅中继 --转发--> 官方大厅
  官方大厅 --code150 RoomCreation(host,port)--> 中继把它改写成 127.0.0.1:30301
  客户端 --UDP--> 30301 房间中继 --转发--> 官方房间（地址从 code150 学）
  ⇒ 两份 jsonl = 官方大厅层 / 官方房间层，逐数据报可读。

用法：
  python tools/udp_proxy.py --listen 30300 --target-file <f> --out <lobby.jsonl> \
      --rewrite-150 127.0.0.1:30301 --room-target-out <room.target.txt>
  python tools/udp_proxy.py --listen 30301 --target-file <room f> --out <room.jsonl>

  --target-file：每次收到**新客户端**的第一个包时重读（BaGate 写真实官方 ip:port）。
  --rewrite-150 host:port：把 S→C 的 150(RoomCreation) 里 host/port 改成这个，proxyPort 强制 0
                 （否则客户端会去挑官方代理）；改写前把真实房间地址写 --room-target-out。

帧在 Lidgren 数据报**里面**（2026-11-17 实测官方 150）：
  datagram = type(1) flags(1) seq?(1) bitsLo(1) bitsHi(1) + payload[nbits/8]
  payload  = internalCode(1) externalCode(1) len(2,LE) + body
  43 7c 00 00 01 | 00 96 1c 00 | 0f '185.132.125.150' f9750000 7c790000 aa180200
  = t=0x43 flags=0x7c bits=0x0100(=256bit=32B) | ic=0 ec=150 len=28 | 主机15 + 端口30201 + proxyPort31100 + inst

记录格式（JSONL，一行一个 UDP 数据报）：
  {"t":毫秒,"dir":"c2s"|"s2c","len":N,"hex":"...","fr":[[ic,ec,len],...],
   "codes":[ic,ec],"plen":len,          # 仅在数据报恰好 1 帧时给（旧口径兼容）
   "rewrote_150":"真实ip:port"}         # 仅改写那一刻
'''
import argparse
import json
import os
import socket
import struct
import threading
import time

LOCK = threading.Lock()
CODE_ROOM_CREATION = 150
UDP_ICMP_RESET_WAIT = 0.5


def _is_conn_reset(e):
    '''WinError 10054 = 对端 ICMP 不可达（官方换了地址/端口就常见）。'''
    return getattr(e, 'winerror', None) == 10054 or getattr(e, 'errno', None) == 10054


def _no_udp_conn_reset(sock):
    '''Windows：对端 ICMP 不可达会让 recvfrom 抛 WinError 10054（归档版就是这样崩的）。
    先试 SIO_UDP_CONNRESET；本机 python 实测**没有**这个常量（2026-12-04），
    所以真正的保活靠调用点的 `_is_conn_reset` 捕获继续。返回 (ok, 原因)。'''
    try:
        sock.ioctl(socket.SIO_UDP_CONNRESET, False)
        return True, ''
    except (AttributeError, OSError) as e:
        return False, '%s: %s' % (e.__class__.__name__, e)


def frames(b):
    '''按 Lidgren 头切分数据报里的消息；返回 [(起始偏移, 头长5, type, frag, 载荷)]。'''
    i = 0
    n = len(b)
    out = []
    while n - i >= 5:
        frag = (b[i + 1] & 1) == 1
        bits = b[i + 3] | (b[i + 4] << 8)
        nb = (bits + 7) // 8
        if nb <= 0 or i + 5 + nb > n:
            break
        out.append((i, 5, b[i], frag, b[i + 5:i + 5 + nb]))
        i += 5 + nb
    return out


def frame_codes(payload):
    '''payload -> [ic, ec, len]；不足 4B 返回 None。'''
    if len(payload) < 4:
        return None
    return [payload[0], payload[1], payload[2] | (payload[3] << 8)]


def decode(b):
    '''单帧数据报的 (codes, plen)；多帧/坏帧返回 (None, None)。'''
    fs = frames(b)
    if len(fs) != 1:
        return None, None
    c = frame_codes(fs[0][4])
    if c is None:
        return None, None
    return [c[0], c[1]], c[2]


def parse_room_creation(body):
    # BitGalaxy 序列化：1 字节主机名长度 + ASCII 主机名 + int32 port + int32 proxyPort + int32 instanceId
    if not body:
        return None
    n = body[0]
    if n == 0 or len(body) < 1 + n + 12:
        return None
    try:
        host = body[1:1 + n].decode('ascii')
    except UnicodeDecodeError:
        return None
    port, proxy_port, inst = struct.unpack_from('<iii', body, 1 + n)
    if not (0 < port < 65536):
        return None
    return host, port, proxy_port, inst


def rewrite_room_creation(datagram, host, port):
    '''把数据报里那条 150 的 host/port 换掉、proxyPort 归零。
    成功返回 (新数据报, 原host, 原port, inst)；不是 150 或改不了返回 None（原因直接打印）。'''
    fs = frames(datagram)
    if len(fs) != 1:
        print('[udp_proxy] 150 未改写: multi-frame(%d)' % len(fs), flush=True)
        return None
    off, hlen, typ, frag, body_frame = fs[0]
    if len(body_frame) < 4 or body_frame[0] != 0 or body_frame[1] != CODE_ROOM_CREATION:
        return None                # 不是 150，正常放行
    parsed = parse_room_creation(body_frame[4:])
    if not parsed:
        print('[udp_proxy] 150 未改写: 载荷解析失败 len=%d hex=%s'
              % (len(body_frame) - 4, body_frame[:64].hex()), flush=True)
        return None
    real_host, real_port, _proxy_port, inst = parsed
    new_body = bytes([len(host)]) + host.encode('ascii') + struct.pack('<iii', port, 0, inst)
    new_frame = bytes([0, CODE_ROOM_CREATION]) + struct.pack('<H', len(new_body)) + new_body
    bits = len(new_frame) * 8
    header = bytes([datagram[off], datagram[off + 1], datagram[off + 2], bits & 0xFF, (bits >> 8) & 0xFF])
    return (datagram[:off] + header + new_frame + datagram[off + hlen + len(body_frame):],
            real_host, real_port, inst)


class Session:
    def __init__(self, client_addr, target, out, rewrite_150=None, room_target_out=None):
        self.client = client_addr
        self.target = target
        self.out = out
        self.rewrite_150 = rewrite_150
        self.room_target_out = room_target_out
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        _no_udp_conn_reset(self.sock)
        self.sock.bind(('0.0.0.0', 0))
        self.sock.settimeout(UDP_ICMP_RESET_WAIT)
        self.alive = True
        self.n_in = 0
        self.n_out = 0
        self.relay = None
        threading.Thread(target=self._server_side, daemon=True).start()

    def log(self, direction, data, extra=None):
        codes, plen = decode(data)
        fr = [c for c in (frame_codes(p) for *_, p in frames(data)) if c]
        rec = {
            't': int(time.time() * 1000),
            'dir': direction,
            'len': len(data),
            'hex': data.hex(),
            'fr': fr,
        }
        if codes:
            rec['codes'] = codes
            rec['plen'] = plen
        if extra:
            rec.update(extra)
        with LOCK:
            self.out.write(json.dumps(rec, ensure_ascii=False) + '\n')
            self.out.flush()

    def from_client(self, data):
        self.n_in += 1
        self.log('c2s', data)
        try:
            self.sock.sendto(data, self.target)
        except OSError as e:
            print('[udp_proxy] c2s sendto %s 失败: %s' % (self.target, e), flush=True)

    def _maybe_rewrite(self, data):
        if not self.rewrite_150:
            return data, None
        got = rewrite_room_creation(data, self.rewrite_150[0], self.rewrite_150[1])
        if not got:
            return data, None
        new_data, real_host, real_port, inst = got
        if self.room_target_out:
            with open(self.room_target_out, 'w', encoding='utf-8') as f:
                f.write('%s:%d' % (real_host, real_port))
        print('[udp_proxy] code150 官方房间 = %s:%d (inst=%d) -> %s:%d'
              % (real_host, real_port, inst, self.rewrite_150[0], self.rewrite_150[1]), flush=True)
        return new_data, {'rewrote_150': '%s:%d' % (real_host, real_port)}

    def _server_side(self):
        warned = False
        while self.alive:
            try:
                data, _ = self.sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError as e:
                # 10054 不是致命错误（官方换端口/丢包），⛔ 不许整条中继就此死掉
                if _is_conn_reset(e):
                    if not warned:
                        warned = True
                        print('[udp_proxy] 对端 ICMP 不可达一次（WinError 10054），继续等', flush=True)
                    continue
                print('[udp_proxy] server-side 退出: %s: %s' % (e.__class__.__name__, e), flush=True)
                break
            self.n_out += 1
            out_data, extra = self._maybe_rewrite(data)
            self.log('s2c', data, extra)
            try:
                self.relay.sendto(out_data, self.client)
            except OSError as e:
                print('[udp_proxy] s2c sendto %s 失败: %s' % (self.client, e), flush=True)
                break


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--listen', type=int, required=True)
    ap.add_argument('--target', default=None, help='ip:port')
    ap.add_argument('--target-file', default=None)
    ap.add_argument('--out', required=True)
    ap.add_argument('--rewrite-150', default=None, help='把 code150 的 host:port 改成这个（proxyPort 归零）')
    ap.add_argument('--room-target-out', default=None)
    a = ap.parse_args()

    rewrite = None
    if a.rewrite_150:
        ip, port = a.rewrite_150.rsplit(':', 1)
        rewrite = (ip, int(port))

    def read_target():
        if a.target:
            ip, port = a.target.rsplit(':', 1)
            return (ip, int(port))
        if a.target_file and os.path.exists(a.target_file):
            txt = open(a.target_file, encoding='utf-8').read().strip()
            if txt:
                ip, port = txt.rsplit(':', 1)
                return (ip, int(port))
        return None

    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    out = open(a.out, 'a', encoding='utf-8')
    listen = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    noreset, why = _no_udp_conn_reset(listen)
    listen.bind(('127.0.0.1', a.listen))
    print('[udp_proxy] listen 127.0.0.1:%d -> %s rewrite150=%s noreset=%s%s'
          % (a.listen, a.target or a.target_file, rewrite, noreset,
             ('' if noreset else ' (' + why + ')')), flush=True)

    sessions = {}
    last_warn = [0.0]
    seen = {'n': 0}
    while True:
        try:
            data, addr = listen.recvfrom(65535)
        except OSError as e:
            if _is_conn_reset(e):
                continue
            raise
        sess = sessions.get(addr)
        if sess is None:
            target = read_target()
            if target is None:
                now = time.time()
                if now - last_warn[0] > 3.0:
                    last_warn[0] = now
                    print('[udp_proxy] 等待 target（%s）：已从 %s 收到 %d 个包，先不丢，等文件出现'
                          % (a.target_file or a.target, addr[0], seen['n']), flush=True)
                seen['n'] += 1
                continue
            sess = Session(addr, target, out, rewrite, a.room_target_out)
            sess.relay = listen
            sessions[addr] = sess
            print('[udp_proxy] session %s -> %s:%d' % (addr, target[0], target[1]), flush=True)
        sess.from_client(data)


if __name__ == '__main__':
    main()
