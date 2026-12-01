#!/usr/bin/env python3
# metapatch.py — 客户端指路（REST/gate URL 劫持）· 搜索式重写 2026-12-01
#
# 为什么重写：旧版把 5 个槽位的**字节偏移**和整文件 sha 写死，游戏一更新（1.3.0 EAC 包）
#   偏移/ sha 全变 ⇒ apply 直接 REFUSE。现在改成「按内容找」：
#     1) 在 global-metadata.dat（以及 GameAssembly.dll，若将来出现副本）里用正则找**所有**
#        api/gate 类官方网址（api.* / gate*.brokenarrowgame.{tech,ru,store,com}）；
#     2) 每个命中按**原长度**换成 http://127.0.0.1:5000/ba-g…（等长，⛔ 零补齐：null 进 URI
#        会让 pinger 回退官方，2026-11-27 真机实测）；长度不够 21B 的网址直接拒写；
#     3) 命中数/种类做闸：必须同时找得到 api.* 与 gate*.*，否则视为游戏换了后端格式 → 拒写；
#     4) 反向 Δ（每处 offset+原字节）落盘，restore 按 Δ 逐字节还原并核对 sha。
#   没有偏移表、没有版本 sha 表：下次更新只要官方域名还在，直接就能打；域名换了会拒写并列出
#   文件里所有 brokenarrowgame 主机，按提示改 PATTERN 即可（不静默打半截）。
# 只动字符串字面量，不碰代码段；GameAssembly.dll 当前实测 0 处（2026-12-01 1.3.0 包）。
# 用法：python metapatch.py [--game PATH] status | apply [--dry-run] | restore
import hashlib
import io
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.realpath(__file__))
STATE = os.path.join(os.path.dirname(HERE), 'state')
DELTA = os.path.join(STATE, 'metapatch.delta.json')

META_REL = os.path.join('BrokenArrow_Data', 'il2cpp_data', 'Metadata', 'global-metadata.dat')
DLL_REL = 'GameAssembly.dll'

#: 官方后端入口（api / gate 家族）；TLD 只认已知四个，避免把相邻字符串吞进来。
PATTERN = rb'https?://(?:api|gate(?:-[a-z0-9]+)?)\.brokenarrowgame\.(?:tech|ru|store|com)'
TARGET_RE = re.compile(PATTERN)
#: 任意 brokenarrowgame 主机（只用于诊断打印，不参与打补丁）。
HOST_RE = re.compile(rb'https?://([A-Za-z0-9.-]*brokenarrowgame[A-Za-z0-9.-]*)')

LOCAL_BASE = b'http://127.0.0.1:5000'          # 21 B
MARKER = b'http://127.0.0.1:5000/ba-g'        # 本工具的补丁指纹（游戏自带的 local 串没有 /ba-g）


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def _detect_game():
    """Steam 注册表 → libraryfolders.vdf → 已知路径；可用 BA_GAME 覆盖。"""
    env = os.environ.get('BA_GAME')
    if env and os.path.isfile(os.path.join(env, 'BrokenArrow.exe')):
        return env
    roots = []
    try:
        import winreg
        for hive, key in (
            (winreg.HKEY_CURRENT_USER, r'Software\Valve\Steam'),
            (winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\Valve\Steam'),
            (winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\WOW6432Node\Valve\Steam'),
        ):
            try:
                with winreg.OpenKey(hive, key) as k:
                    p = winreg.QueryValueEx(k, 'SteamPath')[0]
                    if p:
                        roots.append(p.replace('/', '\\'))
            except OSError:
                pass
    except Exception:
        pass
    libs = []
    for r in roots:
        libs.append(r)
        vdf = os.path.join(r, 'steamapps', 'libraryfolders.vdf')
        try:
            with io.open(vdf, 'r', encoding='utf-8', errors='replace') as f:
                for m in re.finditer(r'"path"\s+"([^"]+)"', f.read()):
                    libs.append(m.group(1).replace('\\\\', '\\'))
        except OSError:
            pass
    for lib in libs:
        g = os.path.join(lib, 'steamapps', 'common', 'broken_arrow')
        if os.path.isfile(os.path.join(g, 'BrokenArrow.exe')):
            return g
    fallback = r'D:\Steam\steamapps\common\broken_arrow'
    return fallback


def paths(game=None):
    g = game or _detect_game()
    return g, os.path.join(g, META_REL), os.path.join(g, DLL_REL)


GAME, META, DLL = paths()


def read(path=None):
    with io.open(path or META, 'rb') as f:
        return f.read()


def scan_targets(data):
    """返回 [(offset, url_bytes), ...]；api/gate 家族全部命中。"""
    return [(m.start(), m.group()) for m in TARGET_RE.finditer(data)]


def marker_count(data):
    return data.count(MARKER)


def classify(data):
    targets = scan_targets(data)
    markers = marker_count(data)
    h = sha(data)
    if targets and markers:
        return 'PARTIAL', h
    if targets:
        return 'ORIGINAL', h
    if markers:
        return 'PATCHED', h
    return 'UNKNOWN', h


def local_for(width):
    """等长本机 URL：/ba-g + x 填充；宽度 < 21B 直接拒绝。"""
    if width < len(LOCAL_BASE):
        raise ValueError('slot %dB < %dB，放不下本机 URL' % (width, len(LOCAL_BASE)))
    if width == len(LOCAL_BASE):
        return LOCAL_BASE
    if width >= len(LOCAL_BASE) + 5:          # 26B 起带 /ba-g 前缀（旧版口径）
        return LOCAL_BASE + b'/ba-g' + b'x' * (width - len(LOCAL_BASE) - 5)
    return LOCAL_BASE + b'/' + b'x' * (width - len(LOCAL_BASE) - 1)


def _hosts(data):
    out = {}
    for m in HOST_RE.finditer(data):
        out[m.group(1)] = out.get(m.group(1), 0) + 1
    return out


def _print_hosts(data):
    hosts = _hosts(data)
    if not hosts:
        print('  （文件里没有 brokenarrowgame 主机）')
        return
    for host, n in sorted(hosts.items()):
        print('  host %-52s x%d' % (host.decode('ascii', 'replace'), n))


def cmd_status(game):
    g, meta, dll = paths(game)
    print('game   :', g)
    print('delta  :', DELTA, '(%s)' % ('存在' if os.path.isfile(DELTA) else '无'))
    for p in (meta, dll):
        if not os.path.isfile(p):
            print('file   :', p, '不存在')
            continue
        data = read(p)
        kind, h = classify(data)
        print('file   :', p)
        print('  size :', len(data))
        print('  sha  :', h)
        print('  state:', kind)
        targets = scan_targets(data)
        if targets:
            for off, url in targets:
                print('  target %-9d %-52s len=%d' % (off, url.decode('ascii'), len(url)))
        if marker_count(data):
            print('  markers:', marker_count(data))
        if kind == 'UNKNOWN':
            _print_hosts(data)
    return 0


def _plan_for(data, path, rel):
    targets = scan_targets(data)
    if not targets:
        return None
    patches = []
    for off, url in targets:
        new = local_for(len(url))
        if len(new) != len(url):
            raise ValueError('local_for(%d) 返回 %dB' % (len(url), len(new)))
        patches.append({'off': off, 'old': url.hex(), 'new': new.hex()})
    return {'path': rel, 'sha_before': sha(data), 'patches': patches}


def cmd_apply(game, dry):
    g, meta, dll = paths(game)
    files = [p for p in (meta, dll) if os.path.isfile(p)]
    if not files:
        print('REFUSE: 找不到 metadata/dll（game=%s）' % g)
        return 2
    states = {}
    datas = {}
    for p in files:
        datas[p] = read(p)
        states[p] = classify(datas[p])[0]
    dll_targets = scan_targets(datas[dll]) if dll in datas else []
    if states[meta] == 'PATCHED' and not dll_targets:
        print('already PATCHED — nothing to do')
        return 0
    # 只写 metadata：GameAssembly.dll 里若出现 URL 副本，说明游戏换存储方式了 —— 拒写并报出来，
    # 不静默只打一半（当前 1.3.0 实测 DLL 0 处）。
    if dll_targets:
        print('REFUSE: GameAssembly.dll 里发现 %d 处官方 URL（不自动改 DLL；先人工确认）' % len(dll_targets))
        for off, url in dll_targets[:10]:
            print('  %-9d %s' % (off, url.decode('ascii')))
        return 2
    if states[meta] != 'ORIGINAL':
        print('REFUSE: metadata state=%s（半补丁/认不出的文件，不写）' % states[meta])
        if states[meta] == 'UNKNOWN':
            _print_hosts(datas[meta])
        return 2

    plan = []
    item = _plan_for(datas[meta], meta, META_REL)
    if item is None:
        print('REFUSE: metadata 没有可打的官方 URL')
        return 2
    plan.append(item)
    targets = scan_targets(datas[meta])
    kinds = set('api' if url.startswith(b'https://api.') else 'gate' for _, url in targets)
    if kinds != {'api', 'gate'}:
        print('REFUSE: metadata 命中种类=%r（必须同时有 api.* 与 gate*.*）' % sorted(kinds))
        _print_hosts(datas[meta])
        return 2
    if any(len(url) < len(LOCAL_BASE) for _, url in targets):
        print('REFUSE: 有官方网址短于 %dB，放不下本机 URL' % len(LOCAL_BASE))
        return 2

    delta = {'format': 2, 'game': g, 'files': []}
    out = {}
    for item in plan:
        p = os.path.join(g, item['path'])
        buf = bytearray(datas[p])
        for s in item['patches']:
            old = bytes.fromhex(s['old'])
            new = bytes.fromhex(s['new'])
            if len(old) != len(new):
                print('FAIL: 补丁长度不等 %d != %d' % (len(old), len(new)))
                return 3
            buf[s['off']:s['off'] + len(old)] = new
        item['sha_after'] = sha(bytes(buf))
        delta['files'].append(item)
        out[p] = bytes(buf)
    total = sum(len(item['patches']) for item in plan)
    print('would patch %d 处（%d 文件）；%d 个官方网址 -> 等长本机 URL' % (total, len(plan), len(targets)))
    for item in plan:
        print('  %-60s %2d 处  %s -> %s' % (item['path'], len(item['patches']),
                                          item['sha_before'][:16], item['sha_after'][:16]))
    if dry:
        print('[dry-run] no write')
        return 0

    os.makedirs(STATE, exist_ok=True)
    with io.open(DELTA, 'w', encoding='utf-8') as f:
        json.dump(delta, f, indent=1)
    for p, data in out.items():
        with io.open(p, 'wb') as f:
            f.write(data)
    # 写后复核：sha + 目标清零 + markers 数
    for item in plan:
        p = os.path.join(g, item['path'])
        got = read(p)
        if sha(got) != item['sha_after']:
            print('FAIL: %s 写后 sha 不符（尝试回滚）' % p)
            for q, d in out.items():
                cur = read(q)
                # 回滚：把 old 写回
                idx = None
                for it in plan:
                    if os.path.join(g, it['path']) == q:
                        idx = it
                if idx:
                    b = bytearray(cur)
                    for s in idx['patches']:
                        old = bytes.fromhex(s['old'])
                        b[s['off']:s['off'] + len(old)] = old
                    with io.open(q, 'wb') as f:
                        f.write(bytes(b))
            return 3
        if scan_targets(got):
            print('FAIL: %s 写后仍有官方网址' % p)
            return 3
    print('APPLIED ok; 反向 Δ =', DELTA)
    return 0


def cmd_restore(game):
    if not os.path.isfile(DELTA):
        print('REFUSE: 没有反向 Δ（%s）' % DELTA)
        return 2
    with io.open(DELTA, 'r', encoding='utf-8') as f:
        delta = json.load(f)
    if delta.get('format') != 2:
        print('REFUSE: Δ 格式 %r 不是 2（旧版 Δ 只适用于旧游戏包）' % delta.get('format'))
        return 2
    files = delta.get('files') or []
    if not files:
        print('REFUSE: Δ 里没有文件条目')
        return 2
    for item in files:
        p = item['path']
        p = p if os.path.isabs(p) else os.path.join(game or _detect_game(), p)
        data = read(p)
        h = sha(data)
        if h == item['sha_before']:
            continue
        if h != item['sha_after']:
            print('REFUSE: %s sha=%s 与 Δ 的 patched=%s 不符（游戏更新过/已还原过）'
                  % (p, h[:16], item['sha_after'][:16]))
            return 2
    changed = 0
    for item in files:
        p = item['path']
        p = p if os.path.isabs(p) else os.path.join(game or _detect_game(), p)
        data = read(p)
        if sha(data) == item['sha_before']:
            continue
        buf = bytearray(data)
        for s in item['patches']:
            old = bytes.fromhex(s['old'])
            buf[s['off']:s['off'] + len(old)] = old
        out = bytes(buf)
        if sha(out) != item['sha_before']:
            print('FAIL: %s 还原后 sha 不符（拒绝写盘）' % p)
            return 3
        with io.open(p, 'wb') as f:
            f.write(out)
        changed += 1
    if changed == 0:
        print('already ORIGINAL — nothing to do')
        return 0
    print('RESTORED ok; %d 文件已恢复为官方原件' % changed)
    return 0


def main():
    args = sys.argv[1:]
    game = None
    if '--game' in args:
        i = args.index('--game')
        if i + 1 >= len(args):
            print('usage: metapatch.py [--game PATH] status | apply [--dry-run] | restore')
            return 1
        game = args[i + 1]
        del args[i:i + 2]
    if not args or args[0] == 'status':
        return cmd_status(game)
    if args[0] == 'apply':
        return cmd_apply(game, '--dry-run' in args)
    if args[0] == 'restore':
        return cmd_restore(game)
    print('usage: metapatch.py [--game PATH] status | apply [--dry-run] | restore')
    return 1


if __name__ == '__main__':
    sys.exit(main())
