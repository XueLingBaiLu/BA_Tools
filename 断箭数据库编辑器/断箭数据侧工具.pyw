# -*- coding: utf-8 -*-
r"""断箭数据侧工具 · 启动器（双击 = 无控制台、无 .cmd、只起一个 python 进程）。

2026-11-02 用户要求：GUI 启动不许「跳几次」。实测：venv 的 Scripts\pythonw.exe 是个 launcher
（249,856 B），它会再拉起 uv 的基础解释器 ⇒ 两个进程。
这里改成：直接起 pyvenv.cfg 里 home 指向的基础解释器，用 PYTHONPATH 指到 venv 的
site-packages + src ⇒ 实测 COUNT=1，import PySide6 / ba_mod_maker 都 OK。
找不到 pyvenv.cfg 就退回 venv 的 pythonw（老行为，仍可用）。

2026-12-01：venv 跨机搬迁修复。B 机实测：整份 clone（含 A 机建的 .venv）搬过去后，
pyvenv.cfg 的 home 仍指 A 机 profile，B 机无此路径 ⇒ 旧逻辑静默退回 uv trampoline ⇒
"failed to spawn Python child process: entity not found (os error 2)"。
现在 home 失效时先修：按 本机 uv python 目录 → 仓内 _vendor\python 找同 minor 的
基础解释器（结构检查＋实跑探针），找到就原子重写 home 再走直起路径；找不到弹可操作
指引。正控尺子：_work/launcher-fix/red_control.py（残 home 下旧启动器 WOULD 落 trampoline）。
"""
import os
import re
import subprocess
from pathlib import Path

HERE = Path(__file__).resolve().parent
WORKSPACE = HERE.parent


def _is_repo(folder):
    """仓的判据是**结构**（有 src/ba_mod_maker），不是名字。"""
    return (folder / "src" / "ba_mod_maker").is_dir()


def repo_dir():
    """找仓根。

    2026-11-09：仓已改名成「断箭数据库编辑器」。原来只按 `BA_Mod_Maker_2.0*` 前缀扫，
    改名后一个候选都不成立 ⇒ repo=None ⇒ 双击就弹「找不到仓内 .venv：None」。
    现在：① 启动器自己就在仓根（HERE）⇒ 先认它；② 否则按结构扫工作区子目录，优先带 .venv 的。
    """
    if _is_repo(HERE):
        return HERE
    fallback = None
    try:
        children = sorted(WORKSPACE.iterdir())
    except OSError:
        return None
    for folder in children:
        if not folder.is_dir() or not _is_repo(folder):
            continue
        if (folder / ".venv").is_dir():
            return folder
        fallback = fallback or folder
    return fallback


def base_pythonw(venv):
    """读 pyvenv.cfg 的 home，拿到基础解释器（绕过 venv launcher 那一跳）。"""
    cfg = venv / "pyvenv.cfg"
    try:
        for line in cfg.read_text(encoding="utf-8", errors="replace").splitlines():
            if "=" not in line:
                continue
            key, value = line.split("=", 1)
            if key.strip().lower() != "home":
                continue
            cand = Path(value.strip()) / "pythonw.exe"
            if cand.is_file():
                return cand
    except Exception:
        pass
    return None


def _cfg_values(venv):
    """pyvenv.cfg → dict（键小写）。读不到返回空 dict。"""
    vals = {}
    try:
        text = (venv / "pyvenv.cfg").read_text(encoding="utf-8", errors="replace")
    except OSError:
        return vals
    for line in text.splitlines():
        if "=" in line:
            key, value = line.split("=", 1)
            vals[key.strip().lower()] = value.strip()
    return vals


def _minor_version(vals):
    """uv 写 version_info=3.12；标准 venv 写 version=3.12.14。都取前两段。"""
    raw = vals.get("version_info") or vals.get("version") or ""
    parts = raw.split(".")
    if len(parts) >= 2 and parts[0].isdigit() and parts[1].isdigit():
        return parts[0] + "." + parts[1]
    return None


def _candidate_roots(repo):
    r"""本机基础解释器候选位：当前用户 uv 托管目录 → 仓内 _vendor\python（离线搬迁位）。"""
    roots = []
    for var in ("APPDATA", "LOCALAPPDATA"):
        base = os.environ.get(var)
        if base:
            roots.append(Path(base) / "uv" / "python")
    roots.append(repo / "_vendor" / "python")
    return roots


def _probe_python(exe, minor):
    """实跑探针：解释器必须真能起来且 minor 一致（防搬坏的空壳目录）。"""
    flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
    try:
        r = subprocess.run(
            [str(exe), "-c", "import sys; sys.stdout.write(sys.version.split()[0])"],
            capture_output=True,
            timeout=30,
            creationflags=flags,
        )
    except (OSError, subprocess.SubprocessError):
        return False
    ver = r.stdout.decode("utf-8", "replace")
    return r.returncode == 0 and ver.startswith(minor + ".")


def find_local_base(repo, minor, probe=True):
    """找本机同 minor 的基础解释器目录；补丁号新的优先（真实目录优先于 junction 别名）。"""
    dll = "python" + minor.replace(".", "") + ".dll"
    cands = []
    for root in _candidate_roots(repo):
        if not root.is_dir():
            continue
        for d in root.glob("cpython-" + minor + "*"):
            need = ("python.exe", "pythonw.exe", dll)
            if all((d / f).is_file() for f in need):
                cands.append(d)

    def patch(d):
        m = re.match(r"cpython-" + re.escape(minor) + r"\.(\d+)", d.name)
        return int(m.group(1)) if m else -1

    cands.sort(key=patch, reverse=True)
    seen = set()
    for d in cands:
        key = str(d.resolve())  # junction 与真实目录同靶 ⇒ 排序后只留优先的那个
        if key in seen:
            continue
        seen.add(key)
        if not probe or _probe_python(d / "python.exe", minor):
            return d
    return None


def repair_relocated_venv(repo, venv, probe=True):
    """venv 是别的机器建的（home 失效）⇒ 找本机基础解释器，原子重写 home 行。

    返回可用解释器目录；找不到返回 None（调用方弹指引）。只动 home 行，其余原样。
    """
    vals = _cfg_values(venv)
    minor = _minor_version(vals)
    if minor is None:
        return None
    base = find_local_base(repo, minor, probe=probe)
    if base is None:
        return None
    cfg = venv / "pyvenv.cfg"
    try:
        lines = cfg.read_text(encoding="utf-8", errors="replace").splitlines(keepends=True)
        out = []
        replaced = False
        for line in lines:
            if "=" in line and line.split("=", 1)[0].strip().lower() == "home":
                eol = "\r\n" if line.endswith("\r\n") else "\n"
                out.append(f"home = {base}{eol}")
                replaced = True
            else:
                out.append(line)
        if not replaced:
            out.append(f"home = {base}\n")
        tmp = cfg.with_name("pyvenv.cfg.tmp")
        tmp.write_text("".join(out), encoding="utf-8")
        os.replace(tmp, cfg)
    except OSError:
        return None
    return base


def launch_env(repo, venv):
    env = dict(os.environ)
    parts = [str(venv / "Lib" / "site-packages"), str(repo / "src")]
    if os.environ.get("PYTHONPATH"):
        parts.append(os.environ["PYTHONPATH"])
    env["PYTHONPATH"] = os.pathsep.join(parts)
    return env


def fail(msg):
    try:
        import tkinter as tk
        import tkinter.messagebox as mb
        root = tk.Tk()
        root.withdraw()
        mb.showerror("断箭数据侧工具", msg)
    except Exception:
        pass


def main():
    repo = repo_dir()
    venv = repo / ".venv" if repo else None
    if repo is None or venv is None or not venv.is_dir():
        fail(
            "找不到仓内 .venv：" + os.linesep + str(venv) + os.linesep
            + "新 clone 请先装 uv，再在仓目录跑：uv sync --all-extras（见 README）。"
        )
        return 1
    base = base_pythonw(venv)
    if base is None and (venv / "pyvenv.cfg").is_file():
        # home 失效（典型：venv 随 clone 从别的机器搬来）⇒ 先修，⛔ 不再静默退回 trampoline。
        fixed = repair_relocated_venv(repo, venv)
        if fixed is None:
            vals = _cfg_values(venv)
            minor = _minor_version(vals) or "?"
            fail(
                "这个 .venv 是在别的机器上建的，home 指向的路径本机不存在：" + os.linesep
                + vals.get("home", "<无 home>") + os.linesep
                + f"本机也没找到可用的 Python {minor}"
                + "（找过：本机 uv python 目录、仓内 _vendor\\python）。"
                + os.linesep + "修法二选一：① 仓目录跑 uv sync --all-extras（联网重建）；"
                + f"② 把 cpython-{minor} 解释器目录放进 _vendor\\python\\ 再双击。"
            )
            return 1
        base = fixed / "pythonw.exe"
    exe = base if base is not None else venv / "Scripts" / "pythonw.exe"
    env = launch_env(repo, venv)
    if os.environ.get("ASSET_MANAGER_TEST"):
        print(f"WOULD={exe} -m ba_mod_maker.app single_proc={base is not None}")
        return 0
    # ⛔ 不带 -X faulthandler：实测 pythonw 下它会直接 exit code=1（静默死），代价是没有崩溃栈。
    subprocess.Popen([str(exe), "-m", "ba_mod_maker.app"], cwd=str(repo), env=env)
    return 0


__name__ == "__main__" and main()