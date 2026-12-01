#!/usr/bin/env python3
# gate_fallback_test.py — BaGate「官方不可用 → 本地兜底」机械尺子（2026-12-01）
#
# 背景（实测）：官方 EAC 维护期 gate --official-auth 转发 /auth/v2/steam 得 502 ⇒ 客户端进不了多人 ⇒ 建不了房。
# 房间流程（hail/22/24/27/150）全在本地 BaServer，不依赖官方；只有账号数据（auth/user/items/triggers）要官方。
#
# 判据（每条都能红）：
#   A 正控：旧 gate + 死官方 → auth 502（证明这把尺子测得出维护期故障）
#   B 新 gate + 死官方 → auth 200 且 Id == FNV1a(t)，t 为本机持久 token（local- 前缀）
#     /user/<id> /items /triggers/all /ab /config/* handshake 全部本地 200 正确形状
#   C 同 state 重启 token 不变；不同 state token 不同（两机 id 不撞）
#   D 新 gate + 假官方 200 → 原样转发（字节级相同）+ auth-map.json 记 token→官方 Id，且未触发兜底
#   E 新 gate 无 --official-auth（纯本地）→ t == local-dev-token（旧行为不回归）
#
# 用法（canonical python）：
#   .venv\Scripts\python.exe BA_Tools\断箭服务端\tools\gate_fallback_test.py ^
#       --new _work\release-build\fallback\gate\BaGate.exe --old 服务端Release\BaGate.exe
# 退出码 0 = 全绿；1 = 有红。
import argparse
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

TOKEN_RE = r'local-[0-9a-f]{8}-[0-9a-f]{12}'

PREFIX_API = '/ba-gxxxxxx'
PREFIX_GATE = '/ba-gxxxxx'

FAKE_AUTH_BODY = json.dumps({
    't': 'official-token-xyz', 'id': 424242, 'cl': {'name': 'OfficialName'},
}, separators=(',', ':')).encode('utf-8')
FAKE_USER_BODY = json.dumps({'id': 424242, 'name': 'OfficialName'}, separators=(',', ':')).encode('utf-8')


def fnv1a(token):
    h = 2166136261
    for ch in token:
        h ^= ord(ch)
        h = (h * 16777619) & 0xFFFFFFFF
    v = h & 0x7FFFFFFF
    return v if v else 1


def port_free(port):
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        s.bind(('127.0.0.1', port))
        return True
    except OSError:
        return False
    finally:
        s.close()


def http(method, url, body=None, headers=None, timeout=15):
    req = urllib.request.Request(url, data=body, method=method)
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return r.status, dict(r.headers), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


class FakeOfficial(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def _send(self, body, ctype='application/json'):
        self.send_response(200)
        self.send_header('Content-Type', ctype)
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        n = int(self.headers.get('Content-Length') or 0)
        if n:
            self.rfile.read(n)
        if self.path.endswith('/auth/v2/steam'):
            self._send(FAKE_AUTH_BODY)
        else:
            self._send(b'null')

    def do_GET(self):
        if self.path.endswith('/user/424242'):
            self._send(FAKE_USER_BODY)
        else:
            self._send(b'null')


class Gate:
    def __init__(self, exe, port, state_dir, log_path, official_auth=True, official_base=None, token=None):
        self.exe, self.port, self.state_dir, self.log_path = exe, port, state_dir, log_path
        self.proc = None
        self.argv = [exe, '--port', str(port), '--state-dir', state_dir, '--log', log_path,
                     '--lobby-host', '127.0.0.1']
        if official_auth:
            self.argv.append('--official-auth')
            if official_base:
                self.argv += ['--official-base', official_base]
            self.argv += ['--official-timeout-ms', '3000']
        if token:
            self.argv += ['--token', token]
        self.env = dict(os.environ)
        self.env['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = os.path.join(state_dir, '_extract')

    def start(self, wait=45):
        os.makedirs(self.state_dir, exist_ok=True)
        os.makedirs(os.path.dirname(self.log_path), exist_ok=True)
        self.proc = subprocess.Popen(self.argv, cwd=os.path.dirname(self.exe), env=self.env,
                                     stdout=subprocess.DEVNULL, stderr=subprocess.STDOUT)
        deadline = time.time() + wait
        while time.time() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError('gate exited rc=%s' % self.proc.returncode)
            try:
                st, _, _ = http('POST', self.base('/handshake'), b'', {'X-Handshake': 'probe'}, timeout=2)
                if st == 200:
                    return self
            except Exception:
                pass
            time.sleep(0.25)
        raise RuntimeError('gate did not become ready in %ss' % wait)

    def base(self, path):
        return 'http://127.0.0.1:%d%s' % (self.port, path)

    def log(self):
        try:
            with open(self.log_path, 'rb') as f:
                return f.read().decode('utf-8', 'replace')
        except OSError:
            return ''

    def stop(self):
        if self.proc and self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=8)


def main():
    try:
        sys.stdout.reconfigure(encoding='utf-8')
    except Exception:
        pass
    ap = argparse.ArgumentParser()
    ap.add_argument('--new', required=True, help='新 BaGate.exe')
    ap.add_argument('--old', default='', help='旧 BaGate.exe（只做正控 A）')
    ap.add_argument('--keep', action='store_true', help='保留临时目录')
    args = ap.parse_args()

    new_exe = os.path.realpath(args.new)
    old_exe = os.path.realpath(args.old) if args.old else None
    if not os.path.isfile(new_exe):
        print('FAIL new exe not found: ' + new_exe)
        return 1

    # ⛔ 临时目录必须落工作区 D 盘：本机 C:\...\Temp 下 .NET 单文件解包会 Error code 5（实测 rc=2147516576）。
    ws = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.realpath(__file__)))))
    root = os.path.join(ws, '_work', 'release-build')
    os.makedirs(root, exist_ok=True)
    work = tempfile.mkdtemp(prefix='gate-fallback-', dir=root)
    gates = []
    fake = None
    fails = []

    def check(name, ok, detail=''):
        print(('  ok   ' if ok else '  FAIL ') + name + (('  ' + detail) if detail else ''))
        if not ok:
            fails.append(name)

    try:
        # ── 假官方（D 用）──────────────────────────────────────────────
        fake_port = 5180
        if not port_free(fake_port):
            raise RuntimeError('port %d busy' % fake_port)
        fake = ThreadingHTTPServer(('127.0.0.1', fake_port), FakeOfficial)
        threading.Thread(target=fake.serve_forever, daemon=True).start()

        state_a = os.path.join(work, 'state-a')
        state_b = os.path.join(work, 'state-b')
        state_c = os.path.join(work, 'state-c')
        state_l = os.path.join(work, 'state-local')

        # ── A 正控：旧 gate + 死官方 = 502 ───────────────────────────
        if old_exe:
            check('A0 old exe exists', os.path.isfile(old_exe), old_exe)
            g = Gate(old_exe, 5183, os.path.join(work, 'state-old'), os.path.join(work, 'old.log'),
                     official_auth=True, official_base='http://127.0.0.1:1')
            gates.append(g)
            g.start()
            st, _, body = http('POST', g.base(PREFIX_API + '/auth/v2/steam'), b'{}',
                               {'Content-Type': 'application/json', 'X-Handshake': 'ctrl'})
            check('A1 old gate + dead official => 502', st == 502, 'status=%s body=%r' % (st, body[:60]))
            check('A2 old gate logged PROXY FAIL', 'PROXY FAIL' in g.log())
            g.stop()
        else:
            print('  skip A (no --old)')

        # ── B 新 gate + 死官方 = 本地兜底 200 ─────────────────────── ─
        g = Gate(new_exe, 5181, state_a, os.path.join(work, 'new-dead.log'),
                 official_auth=True, official_base='http://127.0.0.1:1')
        gates.append(g)
        g.start()
        hs = 'fallback-guid'
        st, hdrs, body = http('POST', g.base(PREFIX_API + '/auth/v2/steam'), b'{}',
                              {'Content-Type': 'application/json', 'X-Handshake': hs})
        check('B1 auth 200 (not 502)', st == 200, 'status=%s body=%r' % (st, body[:80]))
        auth = json.loads(body.decode('utf-8')) if st == 200 else {}
        tok = auth.get('t') or ''
        check('B2 token 本机前缀格式', re.fullmatch(TOKEN_RE, tok) is not None, 't=%r' % tok)
        check('B3 Id == FNV1a(t)', auth.get('Id') == fnv1a(tok), 'Id=%r expect=%r' % (auth.get('Id'), fnv1a(tok)))
        check('B4 X-Handshake echoed', hdrs.get('X-Handshake') == hs, 'echo=%r' % hdrs.get('X-Handshake'))
        pid = auth.get('Id')
        st2, _, b2 = http('GET', g.base(PREFIX_API + '/user/%d' % pid))
        u = json.loads(b2.decode('utf-8')) if st2 == 200 else {}
        check('B5 GET /user/<id> 200 + id', st2 == 200 and u.get('id') == pid, 'status=%s id=%r' % (st2, u.get('id')))
        st3, _, b3 = http('GET', g.base(PREFIX_API + '/user/%d/items' % pid))
        items = json.loads(b3.decode('utf-8')) if st3 == 200 else None
        check('B6 items 200 + 25 ids', st3 == 200 and isinstance(items, list) and len(items) == 25,
              'status=%s n=%r' % (st3, len(items) if isinstance(items, list) else items))
        st4, _, b4 = http('GET', g.base(PREFIX_API + '/user/%d/triggers/all' % pid))
        trig = json.loads(b4.decode('utf-8')) if st4 == 200 else {}
        check('B7 triggers 200 + 69 keys', st4 == 200 and len(trig) == 69, 'status=%s keys=%d' % (st4, len(trig)))
        st5, _, b5 = http('GET', g.base(PREFIX_API + '/user/%d/ab' % pid))
        check('B8 ab == []', st5 == 200 and b5 == b'[]', 'status=%s body=%r' % (st5, b5[:20]))
        st6, _, b6 = http('GET', g.base(PREFIX_API + '/config/anything'))
        check('B9 config null', st6 == 200 and b6 == b'null', 'status=%s body=%r' % (st6, b6[:20]))
        logtxt = g.log()
        check('B10 log PROXY FALLBACK + local token ready',
              'PROXY FALLBACK' in logtxt and 'local token ready' in logtxt)
        tok_file = os.path.join(state_a, 'local-token.txt')
        check('B11 token persisted', os.path.isfile(tok_file) and open(tok_file, encoding='utf-8').read().strip() == tok)
        # B12-B14：官方兜底后账号路由必须全部本地答（20:37 真机 NRE 根因：SteamID 查用户拿到 null）
        st7, _, b7 = http('GET', g.base(PREFIX_API + '/user/76561198401735260'))
        su = json.loads(b7.decode('utf-8')) if st7 == 200 else {}
        check('B12 SteamID user -> object (not null)', st7 == 200 and isinstance(su, dict)
              and su.get('steamId') == '76561198401735260' and su.get('cst') is not None,
              'status=%s body=%r' % (st7, b7[:80]))
        st8, _, b8 = http('POST', g.base(PREFIX_API + '/auth/ping'), b'{}')
        check('B13 auth/ping local 200 in local mode', st8 == 200, 'status=%s body=%r' % (st8, b8[:40]))
        check('B14 log LOCAL AUTH MODE', 'LOCAL AUTH MODE' in g.log())
        g.stop()

        # ── C 同 state 重启 token 不变；不同 state token 不同 ────────
        g2 = Gate(new_exe, 5181, state_a, os.path.join(work, 'new-dead2.log'),
                  official_auth=True, official_base='http://127.0.0.1:1')
        gates.append(g2)
        g2.start()
        _, _, b = http('POST', g2.base(PREFIX_API + '/auth/v2/steam'), b'{}', {'Content-Type': 'application/json'})
        tok2 = json.loads(b.decode('utf-8')).get('t')
        check('C1 restart same state => same token', tok2 == tok, 't=%r vs %r' % (tok2, tok))
        g2.stop()

        g3 = Gate(new_exe, 5182, state_b, os.path.join(work, 'new-dead3.log'),
                  official_auth=True, official_base='http://127.0.0.1:1')
        gates.append(g3)
        g3.start()
        _, _, b = http('POST', g3.base(PREFIX_API + '/auth/v2/steam'), b'{}', {'Content-Type': 'application/json'})
        tok3 = json.loads(b.decode('utf-8')).get('t')
        check('C2 different state => different token', tok3 != tok, 't2=%r t3=%r' % (tok, tok3))
        g3.stop()

        # ── D 新 gate + 假官方 200 = 原样转发 ───────────────────────
        g4 = Gate(new_exe, 5184, state_c, os.path.join(work, 'new-fake.log'),
                  official_auth=True, official_base='http://127.0.0.1:%d' % fake_port)
        gates.append(g4)
        g4.start()
        st, _, body = http('POST', g4.base(PREFIX_API + '/auth/v2/steam'), b'{}',
                           {'Content-Type': 'application/json'})
        check('D1 proxy passthrough 200', st == 200 and body == FAKE_AUTH_BODY,
              'status=%s body=%r' % (st, body[:80]))
        st2, _, b2 = http('GET', g4.base(PREFIX_API + '/user/424242'))
        check('D2 GET /user/424242 proxied', st2 == 200 and b2 == FAKE_USER_BODY,
              'status=%s body=%r' % (st2, b2[:60]))
        amap = os.path.join(state_c, 'auth-map.json')
        rec = {}
        # auth-map 是在响应发出后写的（不阻塞客户端），这里轮询最多 5s
        for _ in range(50):
            if os.path.isfile(amap):
                try:
                    rec = json.loads(open(amap, encoding='utf-8').read())
                except Exception:
                    rec = {}
            if rec.get('official-token-xyz') == 424242:
                break
            time.sleep(0.1)
        check('D3 auth-map token->official id', rec.get('official-token-xyz') == 424242, 'map=%r' % rec)
        logtxt = g4.log()
        check('D4 no fallback on success', 'PROXY FALLBACK' not in logtxt and 'PROXY POST' in logtxt)
        check('D5 no local token written', not os.path.isfile(os.path.join(state_c, 'local-token.txt')))
        g4.stop()

        # ── E 纯本地模式不回归 ───────────────────────────────────── ─
        g5 = Gate(new_exe, 5185, state_l, os.path.join(work, 'local.log'), official_auth=False)
        gates.append(g5)
        g5.start()
        _, _, b = http('POST', g5.base(PREFIX_API + '/auth/v2/steam'), b'{}', {'Content-Type': 'application/json'})
        tok5 = json.loads(b.decode('utf-8')).get('t')
        check('E1 local mode still local-dev-token', tok5 == 'local-dev-token', 't=%r' % tok5)
        g5.stop()

        # ── F 复制来的/旧格式 token 不匹配本机前缀 ⇒ 自动重生成 ──────
        state_f = os.path.join(work, 'state-f')
        os.makedirs(state_f, exist_ok=True)
        with open(os.path.join(state_f, 'local-token.txt'), 'w', encoding='utf-8') as fp:
            fp.write('local-dev-token')
        g6 = Gate(new_exe, 5186, state_f, os.path.join(work, 'new-dead4.log'),
                  official_auth=True, official_base='http://127.0.0.1:1')
        gates.append(g6)
        g6.start()
        _, _, b = http('POST', g6.base(PREFIX_API + '/auth/v2/steam'), b'{}', {'Content-Type': 'application/json'})
        tok6 = json.loads(b.decode('utf-8')).get('t')
        check('F1 legacy/copied token regenerated',
              tok6 != 'local-dev-token' and re.fullmatch(TOKEN_RE, tok6 or '') is not None, 't=%r' % tok6)
        check('F2 token file rewritten', open(os.path.join(state_f, 'local-token.txt'), encoding='utf-8').read().strip() == tok6)
        g6.stop()

    finally:
        for g in gates:
            try:
                g.stop()
            except Exception:
                pass
        if fake:
            fake.shutdown()
        if args.keep:
            print('kept: ' + work)
        else:
            shutil.rmtree(work, ignore_errors=True)

    print('RESULT: ' + ('PASS' if not fails else 'FAIL=%d (%s)' % (len(fails), ', '.join(fails))))
    return 0 if not fails else 1


if __name__ == '__main__':
    sys.exit(main())
