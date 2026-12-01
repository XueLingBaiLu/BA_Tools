#!/usr/bin/env python3
# preflight.py — 真机前置闸（2026-11-27 用户点名：「每次真机总是忘记把 api 接上本地服务端」）
# 判据全能红：
#   1) metadata 必须 PATCHED 且 5 槽恰好填宽（null 进 URI = pinger 回退官方，01:03 真机实测）
#   2) gate 双前缀 handshake 必须 200 + 原样回显（RestPinger op_Inequality，不等即回退官方）
#   3) auth.Id 必须 == FNV-1a(token)（OnEnterLobby TryGetClientById NRE 证据）
# 用法: python preflight.py   （rc=0 才许请用户起游戏；UDP/进程另用 pwsh Get-* 复核）
import hashlib
import io
import json
import os
import sys
import urllib.request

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

    # 1) metadata
    try:
        data = mp.read()
        kind, h = mp.classify(data)
        check('metadata PATCHED', kind == 'PATCHED', 'state=%s sha=%s' % (kind, h[:16]))
        exact = all(cur == (mp.PATCH_API if w == 32 else mp.PATCH_GATE) for _, w, cur in mp.slot_view(data))
        check('5 slots exact-width (no null padding)', exact)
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
        expect = fnv1a(mp_auth_token())
        check('auth.Id == FNV1a(token)', resp.get('Id') == expect, 'Id=%s expect=%s' % (resp.get('Id'), expect))
    except Exception as e:
        check('auth reachable', False, str(e))

    print('RESULT: ' + ('PASS — 可以请用户起游戏' if fail == 0 else 'FAIL=%d — ⛔ 不许起游戏，先修' % fail))
    return 0 if fail == 0 else 1


def mp_auth_token():
    # gate 的固定 token（BaGate/Program.cs Router.AuthToken）；两边必须同值
    return 'local-dev-token'


if __name__ == '__main__':
    sys.exit(main())