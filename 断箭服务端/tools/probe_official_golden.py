#!/usr/bin/env python3
# probe_official_golden.py — 官方抓包单消息 vs 生成契约 的独立对拍（不依赖 C#）
# 判据：官方载荷的每个 top-level field number 必须在对应契约的 ProtoMember tag 集里；
#       反过来契约里哪些 tag 官方没发也列出来（缺省字段，正常）。
# 用法: python probe_official_golden.py
import io
import os
import re
import sys

HERE = os.path.dirname(os.path.realpath(__file__))
ROOT = os.path.dirname(HERE)
UDP = os.path.join(os.path.dirname(ROOT), '归档', '自建服务端-20261126', '_work_db', 'udp')
CONTRACTS = os.path.join(ROOT, 'src', 'BaProto', 'Generated', 'Contracts.g.cs')


def read_varint(b, i):
    v = 0
    shift = 0
    while True:
        x = b[i]
        i += 1
        v |= (x & 0x7F) << shift
        if not x & 0x80:
            return v, i
        shift += 7


def fields(b):
    """top-level protobuf 字段: [(num, wiretype, value_bytes_or_int)]"""
    out = []
    i = 0
    while i < len(b):
        key, i = read_varint(b, i)
        num, wt = key >> 3, key & 7
        if wt == 0:
            v, i = read_varint(b, i)
            out.append((num, wt, v))
        elif wt == 2:
            ln, i = read_varint(b, i)
            out.append((num, wt, b[i:i + ln]))
            i += ln
        elif wt == 5:
            out.append((num, wt, b[i:i + 4])); i += 4
        elif wt == 1:
            out.append((num, wt, b[i:i + 8])); i += 8
        else:
            raise ValueError('wiretype %d @%d' % (wt, i))
    return out


def contract_tags():
    """从 Contracts.g.cs 重解析每个类型的 tag 集（独立第二来源）"""
    tags = {}
    cur = None
    for line in io.open(CONTRACTS, encoding='utf-8'):
        s = line.strip()
        m = re.match(r'public (?:class|struct|interface) (\w+)', s)
        if m:
            cur = m.group(1)
            tags.setdefault(cur, set())
            continue
        m = re.match(r'\[ProtoMember\((\d+)\)\]', s)
        if m and cur:
            tags[cur].add(int(m.group(1)))
    return tags


def main():
    tags = contract_tags()
    samples = [
        ('s2c-msg/s2c-ic0-ec27.bin', 'LobbyOptions'),
        ('s2c-msg/s2c-ic0-ec28.bin', 'ScenarioMeta'),
        ('official-202-custom.bin', None),  # 先判它是 LobbyState 还是 RoomState
    ]
    fail = 0
    for rel, expect in samples:
        p = os.path.join(UDP, rel)
        if not os.path.isfile(p):
            print('MISSING ' + p)
            fail += 1
            continue
        b = io.open(p, 'rb').read()
        try:
            fs = fields(b)
        except Exception as e:
            print('%s: PARSE FAIL %s' % (rel, e))
            fail += 1
            continue
        nums = sorted({n for n, _, _ in fs})
        print('%s (%dB) top-level fields=%s' % (rel, len(b), nums))
        if expect is None:
            # 202 CustomData：RoomState 有 tag13 FightId(long) / tag5 Seed；LobbyState 形状不同
            cands = [n for n in ('RoomState', 'LobbyState') if set(nums) <= tags.get(n, set())]
            print('  subset-of: %s' % cands)
            if not cands:
                print('  ⚠ 不是任何已知契约的子集')
                fail += 1
            continue
        exp = tags.get(expect, set())
        unknown = [n for n in nums if n not in exp]
        missing = sorted(exp - set(nums))
        print('  contract=%s tags=%s' % (expect, sorted(exp)))
        print('  official-not-in-contract=%s contract-not-sent=%s' % (unknown, missing))
        if unknown:
            fail += 1
    print('RESULT: ' + ('OK' if fail == 0 else 'FAIL=%d' % fail))
    return 0 if fail == 0 else 1


if __name__ == '__main__':
    sys.exit(main())