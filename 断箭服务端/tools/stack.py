#!/usr/bin/env python3
# stack.py — 自建服务端三件套启动器（gate TCP5000 / lobby UDP30298 / room UDP30299）
# 用法: python stack.py start|stop|status
# ⛔ 进程存活判定不以此脚本输出为准 —— 用 pwsh 直跑 Get-Process / Get-NetUDPEndpoint 复核。
import json
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.realpath(__file__))
ROOT = os.path.dirname(HERE)
BIN_S = os.path.join(ROOT, 'src', 'BaServer', 'bin', 'Debug', 'net10.0', 'BaServer.exe')
BIN_G = os.path.join(ROOT, 'src', 'BaGate', 'bin', 'Debug', 'net10.0', 'BaGate.exe')
STATE = os.path.join(ROOT, 'state')
PIDFILE = os.path.join(STATE, 'stack.json')
LOGDIR = os.path.join(ROOT, 'logs')


def start():
    os.makedirs(STATE, exist_ok=True)
    os.makedirs(LOGDIR, exist_ok=True)
    if os.path.isfile(PIDFILE):
        print('已有 stack.json —— 先 stop 或手动清理')
        return 1
    env = dict(os.environ)
    # 探针口径的短计时器（真机用默认 60s 部署/1800s 对局：去掉这几行）
    env.setdefault('BA_PREPARE_MS', '20000')
    env.setdefault('BA_DEPLOY_MS', '60000')
    procs = {}
    for name, exe, args in (
        ('gate', BIN_G, ['--port', '5000']),
        ('lobby', BIN_S, ['--role=lobby', '--port=30298']),
        ('room', BIN_S, ['--role=room', '--port=30299']),
    ):
        log = open(os.path.join(LOGDIR, name + '.log'), 'ab')
        p = subprocess.Popen([exe] + args, stdout=log, stderr=subprocess.STDOUT, env=env)
        procs[name] = p.pid
        print('started %-6s pid=%d' % (name, p.pid))
    with open(PIDFILE, 'w') as f:
        json.dump(procs, f)
    print('pids ->', PIDFILE)
    return 0


def stop():
    if not os.path.isfile(PIDFILE):
        print('no stack.json')
        return 0
    procs = json.load(open(PIDFILE))
    for name, pid in procs.items():
        subprocess.run(['taskkill', '/PID', str(pid), '/F'], capture_output=True)
        print('killed %-6s pid=%d' % (name, pid))
    os.remove(PIDFILE)
    return 0


def status():
    if not os.path.isfile(PIDFILE):
        print('stack: stopped (no stack.json)')
        return 0
    procs = json.load(open(PIDFILE))
    for name, pid in procs.items():
        print('%-6s pid=%d（存活请用 pwsh Get-Process 复核）' % (name, pid))
    return 0


if __name__ == '__main__':
    cmd = sys.argv[1] if len(sys.argv) > 1 else 'status'
    sys.exit({'start': start, 'stop': stop, 'status': status}.get(cmd, status)())