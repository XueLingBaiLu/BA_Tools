"""用户级路径与配置 —— **单份出处**（分发口径 2026-12-01）。

产品要装到别人电脑上：⛔ 不许把开发机绝对路径当默认。
工作根 / 用户配置统一落 `%LOCALAPPDATA%\\BA_ModMaker`（自动建）；
环境变量 `BA_WORK_ROOT` 覆盖工作根（开发机指回旧数据目录用）。

本模块零 ba_mod_maker 内部依赖（core / asset_kernel / GUI 都可安全 import）。
"""
from __future__ import annotations

import json
import os
from pathlib import Path

#: 工作根环境变量（保留旧接缝）。
WORK_ENV = "BA_WORK_ROOT"


def work_root() -> Path:
    """工作根：env BA_WORK_ROOT → %LOCALAPPDATA%\\BA_ModMaker（自动建）。"""
    raw = os.environ.get(WORK_ENV, "").strip()
    if raw:
        return Path(raw)
    base = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
    root = Path(base) / "BA_ModMaker"
    root.mkdir(parents=True, exist_ok=True)
    return root


def config_file() -> Path:
    """用户配置（游戏目录选择等）落工作根下 config.json。"""
    return work_root() / "config.json"


def read_config() -> dict:
    """读配置；没有 / 坏了都返回空 dict（⛔ 不抛）。"""
    try:
        data = json.loads(config_file().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def write_config(**updates: object) -> None:
    """合并写配置（原子替换）。值为 None 的键删除。"""
    cfg = read_config()
    for key, value in updates.items():
        if value is None:
            cfg.pop(key, None)
        else:
            cfg[key] = value
    target = config_file()
    target.parent.mkdir(parents=True, exist_ok=True)
    tmp = target.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(cfg, ensure_ascii=False, indent=1), encoding="utf-8")
    os.replace(tmp, target)