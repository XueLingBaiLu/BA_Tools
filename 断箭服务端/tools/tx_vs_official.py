r"""把我们服务端一局的发包序列，与**官方回放包**里的帧序列对照（只读，不连网）。

为什么要它
    官方回放包（`*.replay.zip` 的 `stream/session.bin`）是**官方服务端发给客户端的应用层帧**原件，
    已有客户端自己认过；它就是我们能拿到的"官方服务端输出规格"。而我们的 `room-*.log` 里
    `Diag.Tx` 逐条记着发了什么码。两者放一张表，就能回答三件事：
      ① 我们发了、官方主流量里没有的（多余 / 或只存在于 checkpoint 批次）
      ② 官方发了、我们没发的（缺）
      ③ 同一阶段的相对时刻（以第一次 `152 RoomChangedStatus` 为 0 点）

⚠ 口径（别过度解读）
    · 官方包是**广播视角**（单播不进包）；我们的日志是**每客户端各一行**，所以"次数"不能直接比，
      要么看码集合，要么按广播去重（本工具两个都给）。
    · 官方那局是 38 分钟真对局，我们这份日志是 15s 的探针短时序 —— **时刻只能比"阶段内相对次序"**。

用法
    python tx_vs_official.py --log <room-YYYYMMDD-HHMMSS.log> --pkg <official.replay.zip>
    python tx_vs_official.py --log ... --pkg ... --selftest     # 正控/负控

判据
    ① 正控：官方包必须整读、帧数 > 0；我们的日志必须解析出 >= 1 条 TX；
    ② 负控：不存在的路径 / 空日志必须报错而不是印空表；
    ③ --selftest 里自带"码提取"的单元断言（`relay 81` / `81:13` / `unit death(255)` / `-> 210 spawn`）。
"""
from __future__ import annotations

import argparse
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
WORKSPACE_TOOLS = os.path.abspath(os.path.join(HERE, "..", "..", "..", "tools"))
sys.path.insert(0, WORKSPACE_TOOLS)

import replay_inspect as RI

TX_RE = re.compile(r"^\d{2}:\d{2}:\d{2}\.\d{3}\s+TX\s+->\s+(.*)$")
TS_RE = re.compile(r"^(\d{2}):(\d{2}):(\d{2})\.(\d{3})")


def code_of(tail: str) -> int | None:
    """从 Diag.Tx 的尾部文字里抠出消息号。"""
    tail = tail.strip()
    if not tail:
        return None
    m = re.match(r"relay\s+(\d+)", tail)
    if m:
        return int(m.group(1))
    m = re.match(r"unit death\((\d+)\)", tail)
    if m:
        return int(m.group(1))
    m = re.match(r"(\d+):(\d+)", tail)          # 81:13 phase ... / 122:4 ...
    if m:
        return int(m.group(1))
    m = re.match(r"(\d+)", tail)
    if m:
        return int(m.group(1))
    return None


def parse_log(path: str) -> list[dict]:
    if not os.path.isfile(path):
        raise SystemExit(f"日志不存在: {path}")
    out = []
    with open(path, encoding="utf-8", errors="replace") as fh:
        for line in fh:
            m = TX_RE.match(line)
            if not m:
                continue
            code = code_of(m.group(1))
            if code is None:
                continue
            t = TS_RE.match(line)
            ms = (int(t.group(1)) * 3600 + int(t.group(2)) * 60 + int(t.group(3))) * 1000 + int(t.group(4)) if t else 0
            out.append({"code": code, "ms": ms, "tail": m.group(1).strip()})
    if not out:
        raise SystemExit(f"日志里没有解析出任何 TX 行: {path}")
    return out


def parse_official(pkg_path: str) -> list[dict]:
    if not os.path.isfile(pkg_path):
        raise SystemExit(f"回放包不存在: {pkg_path}")
    pkg = RI.load_pkg(pkg_path)
    rec = RI.stream_of(pkg)
    out = []
    for m in rec["messages"]:
        p = RI.parse_packet(m["data"])
        code = p["external"] if p["internal"] == 0 and p["external"] is not None else p["internal"]
        where = "app" if p["internal"] == 0 else "internal"
        out.append({"code": int(code), "ms": m["timeMs"], "where": where, "len": p["payloadLen"]})
    if not out:
        raise SystemExit("官方包里没有帧")
    return out


def first_ms(rows: list[dict], code: int) -> int | None:
    for r in rows:
        if r["code"] == code:
            return r["ms"]
    return None


def hist(rows: list[dict]) -> dict[int, int]:
    h: dict[int, int] = {}
    for r in rows:
        h[r["code"]] = h.get(r["code"], 0) + 1
    return h


def main() -> int:
    ap = argparse.ArgumentParser(description="服务端 Tx 序列 vs 官方回放帧序列（只读）")
    ap.add_argument("--log")
    ap.add_argument("--pkg")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()

    if a.selftest:
        fails = 0
        cases = {"210 spawn netId=4": 210, "relay 81 to 1 peer": 81, "81:13 phase 0 end": 81,
                 "unit death(255) netId=5": 255, "85 BuildingSync": 85, "122:4 economy": 122,
                 "152 status=20 (InProcess)": 152}
        for tail, want in cases.items():
            got = code_of(tail)
            ok = got == want
            print(f"  {'ok  ' if ok else 'FAIL'} code_of({tail!r}) = {got}（期望 {want}）")
            fails += 0 if ok else 1
        print(f"\nselftest {'OK' if fails == 0 else f'FAILED({fails})'}")
        return 0 if fails == 0 else 1

    if not a.log or not a.pkg:
        raise SystemExit("需要 --log 与 --pkg（或用 --selftest）")

    ours = parse_log(a.log)
    off = parse_official(a.pkg)

    # 以第一次 152（RoomChangedStatus）为对齐 0 点；没有就用首行
    base_ours = first_ms(ours, 152) or ours[0]["ms"]
    base_off = first_ms(off, 152) or off[0]["ms"]
    ho, hf = hist(ours), hist(off)

    print(f"我们: {a.log}")
    print(f"  TX 行 {len(ours)} 条 / 不同码 {len(ho)} 个；对齐0点(t=152) = {base_ours} ms")
    print(f"官方: {a.pkg}")
    print(f"  帧 {len(off)} 条 / 不同码 {len(hf)} 个；对齐0点(t=152) = {base_off} ms")

    print("\n=== 双方都发过的码（相对时刻，单位 ms；官方是 38 分钟真局、我们是 15s 探针） ===")
    print(f"{'码':>4} {'我们首次':>9} {'官方首次':>9} {'我们条数':>9} {'官方条数':>9}")
    for code in sorted(set(ho) & set(hf)):
        o1, f1 = first_ms(ours, code), first_ms(off, code)
        print(f"{code:>4} {(o1 - base_ours) if o1 is not None else -1:>9} {(f1 - base_off) if f1 is not None else -1:>9} {ho[code]:>9} {hf[code]:>9}")

    only_ours = sorted(set(ho) - set(hf))
    only_off = sorted(set(hf) - set(ho))
    print(f"\n=== 我们发了、官方主流量里 0 条（{len(only_ours)} 个）===")
    print("  " + (", ".join(f"{c}×{ho[c]}" for c in only_ours) if only_ours else "（无）"))
    print("  注：官方把这些放在 checkpoints/*.bin 里（主流量 0 条 = 官方只在补世界批次发），不等于多余。"
          if 203 in only_ours or 85 in only_ours else "")
    print(f"\n=== 官方发了、我们没发（{len(only_off)} 个）===")
    top = sorted(only_off, key=lambda c: -hf[c])[:20]
    print("  " + (", ".join(f"{c}×{hf[c]}" for c in top) if top else "（无）"))
    print("  注：官方那局 38 分钟、含 127k 帧；我们只跑 15s 探针 —— 只有「我们全程都没发过」才算缺，"
          "单看这张表只能当线索。")
    return 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    raise SystemExit(main())
