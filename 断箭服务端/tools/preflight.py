#!/usr/bin/env python3
# preflight.py — 真机前置闸（2026-11-27 用户点名：「每次真机总是忘记把 api 接上本地服务端」）
# 判据全能红：
# 判据全能红：
#   1) metadata 必须 PATCHED：官方 api/gate 网址清零 + 本机 marker 存在（搜索式，不认固定槽位/版本 sha）
#   2) gate 双前缀 handshake 必须 200 + 原样回显（RestPinger op_Inequality，不等即回退官方）
#   3) auth.Id == FNV-1a(auth.t)（纯本地/维护兜底模式可判；hybrid 官方在线时预检合成不了 Steam ticket ⇒ 跳过）
# 用法: python preflight.py   （rc=0 才许请用户起游戏；UDP/进程另用 pwsh Get-* 复核）
import hashlib
import io
import json
import os
import sys
import urllib.error
import urllib.request

for _s in (sys.stdout, sys.stderr):
    try:
        _s.reconfigure(encoding='utf-8', errors='replace')
    except Exception:
        pass

HERE = os.path.dirname(os.path.realpath(__file__))
sys.path.insert(0, HERE)
import metapatch as mp

BASE = 'http://127.0.0.1:5000'
PREFIXES = ('/ba-gxxxxxx', '/ba-gxxxxx')


def fnv1a(token):
    h = 2166136261
    for ch in token:
        h ^= ord(ch)
        h = (h * 16777619) & 0xFFFFFFFF
    v = h & 0x7FFFFFFF
    return v if v else 1


def main():
    fail = 0

    def check(name, ok, detail=''):
        nonlocal fail
        print(('  ok   ' if ok else '  FAIL ') + name + (('  ' + detail) if detail else ''))
        if not ok:
            fail += 1

    # 1) metadata（搜索式：判据 = 官方目标清零 + 本机 marker 存在，不再认固定槽位/版本 sha）
    try:
        data = mp.read()
        kind, h = mp.classify(data)
        check('metadata PATCHED', kind == 'PATCHED', 'state=%s sha=%s' % (kind, h[:16]))
        left = mp.scan_targets(data)
        check('no official api/gate URL left', len(left) == 0, 'left=%d' % len(left))
        mk = mp.marker_count(data)
        check('local markers present', mk > 0, 'markers=%d' % mk)
    except Exception as e:
        check('metadata readable', False, str(e))

    # 2) handshake 双前缀
    for p in PREFIXES:
        guid = 'preflight-%d' % os.getpid()
        req = urllib.request.Request(BASE + p + '/handshake', data=b'', method='POST')
        req.add_header('X-Handshake', guid)
        try:
            with urllib.request.urlopen(req, timeout=3) as r:
                echo = r.headers.get('X-Handshake', '')
                check('handshake %s' % p, r.status == 200 and echo == guid, 'status=%s echo=%s' % (r.status, echo))
        except Exception as e:
            check('handshake %s' % p, False, str(e))

    # 3) auth id 口径
    try:
        req = urllib.request.Request(BASE + PREFIXES[0] + '/auth/v2/steam', data=b'{}', method='POST')
        req.add_header('Content-Type', 'application/json')
        with urllib.request.urlopen(req, timeout=3) as r:
            resp = json.loads(r.read().decode('utf-8'))
        # 2026-12-01：官方维护期 gate 会改用本机持久 token（local-*），判据以响应里的 t 为准：
        #   Id == FNV1a(auth.t) 在「本地兜底 / 纯本地」模式成立。
        expect = fnv1a(resp.get('t') or '')
        check('auth.Id == FNV1a(auth.t)', resp.get('Id') == expect,
              'Id=%s expect=%s t=%r' % (resp.get('Id'), expect, resp.get('t')))
    except urllib.error.HTTPError as e:
        # hybrid 且官方在线：{} 不是合法 Steam ticket，官方回 400/401/403（gate 原样透传）。
        # 预检合成不了真 ticket ⇒ 这一项跳过；5xx 才算 gate 坏。
        if e.code in (400, 401, 403):
            print('  skip auth 判据：HTTP %d（hybrid 官方在线，预检无法合成 Steam ticket）' % e.code)
        else:
            check('auth reachable', False, 'HTTP %d' % e.code)
    except Exception as e:
        check('auth reachable', False, str(e))

    print('RESULT: ' + ('PASS — 可以请用户起游戏' if fail == 0 else 'FAIL=%d — ⛔ 不许起游戏，先修' % fail))
    return 0 if fail == 0 else 1


if __name__ == '__main__':
    sys.exit(main())