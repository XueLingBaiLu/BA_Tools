#!/usr/bin/env python3
# metapatch.py — 客户端指路（通道① REST 劫持）· 重做版 2026-11-27
#
# 原理（二代 A 级读数继承，现盘已复核）：global-metadata.dat 的 il2cpp 字符串字面量池里
#   5 个定长槽装官方 REST base URL；改成**恰好填满槽宽**的本机 URL（⛔ 零补齐：null 进 URI
#   会让 pinger 失败回退官方，2026-11-27 真机实测）：API 32B=/ba-gxxxxxx · GATE 31B=/ba-gxxxxx。
#   槽位（2026-11-16 18:21 游戏更新后重记，v39）：
#     API  32B: 1042714 / 14709349 / 14709416  = "https://api.brokenarrowgame.tech"
#     GATE 31B: 1043643 / 14709449             = "https://gate.brokenarrowgame.ru"
#   现盘 ORIGINAL sha = 13B16D66…EE8C9E（2026-11-27 实测匹配）。
# 安全闸：
#   - apply 前必须 sha==ORIGINAL 且 5 槽内容全等原值（半补丁/外来文件一律拒绝）
#   - 反向 Δ 落盘（state/metapatch.delta.json），restore 后必须 sha==ORIGINAL
#   - ⛔ 只动 global-metadata.dat；⛔ 不碰 GameAssembly.dll / .orig
# 口径说明：pinger 仍会探测 .store 等未补丁域名（遥测噪声）；整局零外连判据靠
#   hosts/防火墙/专用账号（设计 §6，真机阶段用户侧配置），本工具只负责游戏后端指路。
# 用法：python metapatch.py status | apply [--dry-run] | restore
import hashlib
import io
import json
import os
import sys

GAME = r'D:\Steam\steamapps\common\broken_arrow'
META = os.path.join(GAME, 'BrokenArrow_Data', 'il2cpp_data', 'Metadata', 'global-metadata.dat')
HERE = os.path.dirname(os.path.realpath(__file__))
STATE = os.path.join(os.path.dirname(HERE), 'state')
DELTA = os.path.join(STATE, 'metapatch.delta.json')

SLOTS_API = (1042714, 14709349, 14709416)
SLOTS_GATE = (1043643, 14709449)
URL_API = b'https://api.brokenarrowgame.tech'      # 32 B
URL_GATE = b'https://gate.brokenarrowgame.ru'       # 31 B
# ★ 必须**恰好填满槽宽**（二代头注 A 级：exactly 32 bytes => no terminator is ever needed）。
#   短 URL + 零补齐会把 \0 留在字面量里 ⇒ 客户端 URI 带 null ⇒ pinger Warning ⇒ 回退官方
#   （2026-11-27 01:03 真机实测复现：30B URL 补 2 零 → Selected RestApiAddress=官方 .store）。
PATCH_API = b'http://127.0.0.1:5000/ba-gxxxxxx'     # 恰好 32 B
PATCH_GATE = b'http://127.0.0.1:5000/ba-gxxxxx'     # 恰好 31 B
SHA_ORIGINAL = '13B16D66497597BAB9047228122CAA6295C92496300295BFA77D4A3E78EE8C9E'


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def read():
    with io.open(META, 'rb') as f:
        return f.read()


def slot_view(data):
    out = []
    for off in SLOTS_API:
        out.append((off, 32, data[off:off + 32]))
    for off in SLOTS_GATE:
        out.append((off, 31, data[off:off + 31]))
    return out


def classify(data):
    h = sha(data)
    if h == SHA_ORIGINAL:
        return 'ORIGINAL', h
    patched = all(cur == (PATCH_API if width == 32 else PATCH_GATE) for _, width, cur in slot_view(data))
    if patched:
        return 'PATCHED', h
    return 'UNKNOWN', h


def cmd_status():
    data = read()
    kind, h = classify(data)
    print('file   :', META)
    print('size   :', len(data))
    print('sha256 :', h)
    print('state  :', kind)
    for off, width, cur in slot_view(data):
        print('  slot %-9d (%dB): %r' % (off, width, cur.rstrip(b'\0')))
    return 0


def encode(url, width):
    # 机械闸：恰好填满槽宽，⛔ 不许零补齐（null 进 URI = 真机回退官方，已实测）
    if len(url) != width:
        raise SystemExit('REFUSE: url %dB != slot %dB (must fill exactly, no zero padding)' % (len(url), width))
    return url


def cmd_apply(dry):
    data = read()
    kind, h = classify(data)
    if kind == 'PATCHED':
        print('already PATCHED (sha=%s) — nothing to do' % h)
        return 0
    if kind != 'ORIGINAL':
        print('REFUSE: state=%s sha=%s（不是出厂原件，不许写）' % (kind, h))
        return 2
    for off, width, cur in slot_view(data):
        expect = URL_API if width == 32 else URL_GATE
        if cur != expect:
            print('REFUSE: slot %d 内容 %r != 原值 %r' % (off, cur, expect))
            return 2
    buf = bytearray(data)
    delta = {'sha_original': h, 'slots': []}
    for off, width, cur in slot_view(data):
        new = encode(PATCH_API if width == 32 else PATCH_GATE, width)
        delta['slots'].append({'off': off, 'width': width, 'old': cur.hex()})
        buf[off:off + width] = new
    out = bytes(buf)
    new_sha = sha(out)
    delta['sha_patched'] = new_sha
    print('would write %d slots; sha %s -> %s' % (len(delta['slots']), h[:16], new_sha[:16]))
    if dry:
        print('[dry-run] no write')
        return 0
    os.makedirs(STATE, exist_ok=True)
    with io.open(DELTA, 'w', encoding='utf-8') as f:
        json.dump(delta, f, indent=1)
    # 写盘（游戏根写入需用户明确许可；本命令被调用即视为许可）
    with io.open(META, 'wb') as f:
        f.write(out)
    check = read()
    if sha(check) != new_sha:
        print('FAIL: 写后复核 sha 不符！')
        return 3
    print('APPLIED ok; 反向 Δ =', DELTA)
    return 0


def cmd_restore():
    if not os.path.isfile(DELTA):
        print('REFUSE: 没有反向 Δ（%s）' % DELTA)
        return 2
    with io.open(DELTA, 'r', encoding='utf-8') as f:
        delta = json.load(f)
    data = read()
    kind, h = classify(data)
    if kind == 'ORIGINAL':
        print('already ORIGINAL — nothing to do')
        return 0
    # 还原判据 = 整文件 sha 等于 delta 记录的 patched sha（跨工具版本稳健）
    if h != delta.get('sha_patched', '') and kind != 'PATCHED':
        print('REFUSE: state=%s sha=%s（不是本工具打的补丁，不许还原）' % (kind, h[:16]))
        return 2
    buf = bytearray(data)
    for s in delta['slots']:
        old = bytes.fromhex(s['old'])
        off, width = s['off'], s['width']
        buf[off:off + width] = old
    out = bytes(buf)
    if sha(out) != delta['sha_original']:
        print('FAIL: 还原后 sha != 出厂 sha（拒绝写盘）')
        return 3
    with io.open(META, 'wb') as f:
        f.write(out)
    print('RESTORED ok; sha == ORIGINAL', delta['sha_original'][:16])
    return 0


def main():
    args = sys.argv[1:]
    if not args or args[0] == 'status':
        return cmd_status()
    if args[0] == 'apply':
        return cmd_apply('--dry-run' in args)
    if args[0] == 'restore':
        return cmd_restore()
    print('usage: metapatch.py status | apply [--dry-run] | restore')
    return 1


if __name__ == '__main__':
    sys.exit(main())