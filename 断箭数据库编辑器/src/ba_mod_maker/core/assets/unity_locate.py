"""Unity 编辑器定位 —— **单份出处**（分发口径 2026-12-01）。

顺序：env `BA_UNITY_EDITOR` / 旧接缝 `UNITBUILD_UNITY_EXE`（严格：设了但不在 ⇒ None）
→ Unity Hub 安装位（Hub 配置 secondaryInstallPath / 注册表 Installer /
Program Files 默认 Hub Editor 目录）→ 固定候选**最后兜底**。

⛔ 别在第二处写 Hub 搜索：vt_bake / unity_prefab / unity_build / Blender 面板
都经 :func:`find_unity_editor`。造包需 Unity 是**外部依赖**（本函数只定位，不安装）。
"""
from __future__ import annotations

import json
import os
import re
from pathlib import Path

#: 固定候选 —— 最后兜底（开发机实测位；别人机器上多半不在，靠上面的发现）。
LEGACY_UNITY_CANDIDATES: tuple[Path, ...] = (
    Path(r"D:\Unity\6000.3.24f1\Editor\Unity.exe"),
)

_VER = re.compile(r"(\d{4})\.(\d+)\.(\d+)")


def _hub_roots() -> list[Path]:
    """Unity Hub 可能的编辑器安装根（配置 / 注册表 / 默认目录）。"""
    roots: list[Path] = []
    appdata = os.environ.get("APPDATA")
    if appdata:
        cfg = Path(appdata) / "UnityHub" / "secondaryInstallPath.json"
        try:
            data = json.loads(cfg.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            data = None
        raw = data if isinstance(data, str) else (
            data.get("path") if isinstance(data, dict) else None)
        if raw:
            roots.append(Path(str(raw)))
    for var in ("ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA"):
        base = os.environ.get(var)
        if base:
            roots.append(Path(base) / "Unity" / "Hub" / "Editor")
    if os.name == "nt":
        import winreg

        try:
            with winreg.OpenKey(
                winreg.HKEY_CURRENT_USER, r"Software\Unity Technologies\Installer"
            ) as key:
                for i in range(winreg.QueryInfoKey(key)[0]):
                    sub = winreg.EnumKey(key, i)
                    with winreg.OpenKey(key, sub) as sk:
                        loc, _ = winreg.QueryValueEx(sk, "Location")
                    if loc:
                        roots.append(Path(str(loc)))
        except OSError:
            pass
    return roots


def _version_key(path: Path) -> tuple[int, int, int]:
    m = _VER.search(str(path))
    return (int(m.group(1)), int(m.group(2)), int(m.group(3))) if m else (0, 0, 0)


def find_unity_editor() -> Path | None:
    """定位 Unity.exe。找不到返回 None（调用方自己降级 / 报错，⛔ 不猜）。

    多个版本时**版本号大的优先**（游戏是 Unity 6000 代；拿 2022 开 6 的工程必败，
    见 vt_bake 模块头）。env 设了但路径不在 ⇒ None（严格，与旧接缝一致）。
    """
    for var in ("BA_UNITY_EDITOR", "UNITBUILD_UNITY_EXE"):
        raw = os.environ.get(var, "").strip()
        if raw:
            cand = Path(raw)
            return cand if cand.is_file() else None
    cands: list[Path] = []
    for root in _hub_roots():
        direct = root / "Editor" / "Unity.exe"
        if direct.is_file():
            cands.append(direct)
        try:
            children = sorted(root.iterdir())
        except OSError:
            continue
        for child in children:
            cand = child / "Editor" / "Unity.exe"
            if cand.is_file():
                cands.append(cand)
    cands.extend(LEGACY_UNITY_CANDIDATES)
    uniq = list(dict.fromkeys(cands))
    uniq.sort(key=_version_key, reverse=True)
    for cand in uniq:
        if cand.is_file():
            return cand
    return None