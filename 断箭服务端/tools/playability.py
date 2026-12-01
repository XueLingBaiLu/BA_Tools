#!/usr/bin/env python3
# playability.py — 「用户能不能玩」判定器（⛔ 不再拿协议字节冒充画面）
# 判据＝客户端日志里画面状态的硬关联：
#   可见：GameRoom entered + Scenario controller loaded，且其后⛔无二次 "Start loading battle"、⛔无 NRE
#   可玩：可见 + 经济/出兵消息在流（122/80/15）＝用户真在画面里操作
# 用法: python playability.py [游戏日志路径]（默认最新）
import os
import re
import sys

sys.stdout.reconfigure(encoding='utf-8', errors='replace')

GAMELOGS = r'D:\Steam\steamapps\common\broken_arrow\GameLogs'
HERE = os.path.dirname(os.path.realpath(__file__))
ROOMLOG = os.path.join(os.path.dirname(HERE), 'logs', 'room.log')


def latest():
    fs = [os.path.join(GAMELOGS, f) for f in os.listdir(GAMELOGS) if f.startswith('Gamelog__')]
    return max(fs, key=os.path.getmtime)


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else latest()
    print('log:', os.path.basename(path))
    lines = open(path, encoding='utf-8', errors='replace').read().splitlines()
    text = '\n'.join(lines)

    def idx(pat):
        for i, l in enumerate(lines):
            if re.search(pat, l):
                return i
        return -1

    def last(pat):
        r = -1
        for i, l in enumerate(lines):
            if re.search(pat, l):
                r = i
        return r

    login = idx(r'Login success')
    lobby = idx(r'Init lobby screen')
    gameroom = idx(r'GameRoom entered')
    loaded = idx(r'Scenario controller loaded')
    print('  登录 %s · 大厅 %s · GameRoom %s · scenario loaded %s' % (
        '✓' if login >= 0 else '✗', '✓' if lobby >= 0 else '✗',
        '✓' if gameroom >= 0 else '✗', '✓' if loaded >= 0 else '✗'))

    # 关键：loaded 之后有没有二次加载 / NRE（遮罩复发的硬关联）
    anchor = max(loaded, gameroom)
    second_load = -1
    nre = -1
    if anchor >= 0:
        for i in range(anchor + 1, len(lines)):
            if 'Start loading battle' in lines[i] and second_load < 0:
                second_load = i
            if ('NullReferenceException' in lines[i] or 'ThrowNullReferenceException' in lines[i]) and nre < 0:
                nre = i
    visible = gameroom >= 0 and loaded >= 0 and second_load < 0 and nre < 0
    print('  loaded 后二次加载: %s · NRE: %s' % (
        ('✗ 行%d' % (second_load + 1)) if second_load >= 0 else '无 ✓',
        ('✗ 行%d' % (nre + 1)) if nre >= 0 else '无 ✓'))

    # 可玩＝可见＋操作流（服务端侧 122/80/15 或客户端 spawn）
    op = False
    if os.path.isfile(ROOMLOG):
        rt = open(ROOMLOG, encoding='utf-8', errors='replace').read()
        op = bool(re.search(r'code=122|code=80|210 spawn', rt))
    spawn_cli = idx(r'SendSpawnUnit|SpawnRemote')
    playable = visible and (op or spawn_cli >= 0)
    print('  操作流（122/80/210）: %s' % ('✓' if op or spawn_cli >= 0 else '✗'))

    if playable:
        print('VERDICT: 可玩 —— 画面应无遮罩，用户已在操作')
        return 0
    if visible:
        print('VERDICT: 可见但无操作流 —— 画面应无遮罩；用户尚未操作或操作未上报')
        return 0
    # 被挡：给出具体原因
    if second_load >= 0:
        print('VERDICT: ⛔ 遮罩复发 —— loaded 后二次加载（行%d），查 54/81 发射源' % (second_load + 1))
    elif nre >= 0:
        print('VERDICT: ⛔ NRE（行%d）—— 读栈定位' % (nre + 1))
    elif gameroom < 0:
        print('VERDICT: ⛔ 未进 GameRoom —— Battle 切换未发生（查 154/152=1/202#2）')
    elif loaded < 0:
        print('VERDICT: ⛔ scenario 未 loaded —— 加载卡住')
    else:
        print('VERDICT: ⛔ 未知阻塞 —— 读日志尾')
    return 1


if __name__ == '__main__':
    sys.exit(main())