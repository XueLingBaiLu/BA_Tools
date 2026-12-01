"""分发口径（2026-12-01）：路径发现单份＋用户级默认 的模块级测试。

正控尺子：把固定候选清空后，Steam 注册表/Hub 配置发现**仍须成立**——
否则「自动发现」只是摆设（旧固定列表在替它干活）。
"""
from __future__ import annotations

import json
import os
import sys
from pathlib import Path

import pytest

from ba_mod_maker import paths
from ba_mod_maker.core.assets import game, unity_locate

EXTRACTOR = Path(__file__).resolve().parents[2] / "断箭模型提取器"


@pytest.fixture()
def isolated_config(tmp_path, monkeypatch):
    """配置/工作根指到 tmp，清掉 BA_* 接缝（⛔ 不碰真用户配置）。"""
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path / "local"))
    monkeypatch.delenv("BA_WORK_ROOT", raising=False)
    monkeypatch.delenv("BA_MOD_MAKER_GAME", raising=False)
    monkeypatch.delenv("BA_GAME", raising=False)
    return tmp_path


def _fake_game(root: Path) -> Path:
    g = root / "fake_game"
    (g / "BrokenArrow_Data" / "StreamingAssets" / "aa").mkdir(parents=True)
    (g / "BrokenArrow_Data" / "StreamingAssets" / "aa" / "catalog.bin").write_bytes(b"x")
    (g / "BrokenArrow.exe").write_bytes(b"x")
    return g


# --------------------------------------------------------------------------- #
# paths：用户级工作根 + 配置
# --------------------------------------------------------------------------- #

def test_work_root_user_level(isolated_config):
    root = paths.work_root()
    assert root == isolated_config / "local" / "BA_ModMaker"
    assert root.is_dir()  # 自动建


def test_work_root_env_override(isolated_config, monkeypatch):
    monkeypatch.setenv("BA_WORK_ROOT", str(isolated_config / "elsewhere"))
    assert paths.work_root() == isolated_config / "elsewhere"


def test_config_roundtrip_and_delete(isolated_config):
    paths.write_config(game_root="X:\\some\\game")
    assert paths.read_config()["game_root"] == "X:\\some\\game"
    paths.write_config(game_root=None)
    assert "game_root" not in paths.read_config()


# --------------------------------------------------------------------------- #
# game：Steam 发现（正控：固定候选清空仍成立）
# --------------------------------------------------------------------------- #

def test_vdf_libraries_parse(tmp_path):
    steam = tmp_path / "steam"
    (steam / "steamapps").mkdir(parents=True)
    (steam / "steamapps" / "libraryfolders.vdf").write_text(
        '"libraryfolders"\n{\n\t"0"\n\t{\n\t\t"path"\t\t"D:\\\\Steam"\n\t}\n'
        '\t"1"\n\t{\n\t\t"path"\t\t"E:\\\\Games"\n\t}\n}\n', encoding="utf-8")
    libs = game._vdf_libraries(steam)
    assert libs == [Path(r"D:\Steam"), Path(r"E:\Games")]


def test_steam_discovery_without_fixed_candidates(isolated_config, monkeypatch):
    """正控：CANDIDATES 清空＋无 env＋无用户选择 ⇒ 仍靠注册表/VDF 找到真游戏。"""
    if not game.steam_install_paths():
        pytest.skip("本机没有 Steam 注册表项")
    monkeypatch.setattr(game, "CANDIDATES", ())
    root = game.find_game_root()
    assert root is not None, "固定候选清空后 Steam 自动发现必须成立"
    assert game.is_game_root(root)
    libs = [str(p).lower() for p in game.steam_install_paths()]
    assert any(str(root).lower().startswith(lib) for lib in libs)


def test_user_choice_wins_then_clear(isolated_config, monkeypatch):
    fake = _fake_game(isolated_config)
    monkeypatch.setattr(game, "CANDIDATES", ())
    game.set_user_game_root(fake)
    assert game.find_game_root() == fake
    game.set_user_game_root(None)
    assert game.find_game_root() != fake or game.steam_install_paths()


def test_env_strict_invalid(isolated_config, monkeypatch):
    monkeypatch.setenv("BA_GAME", str(isolated_config / "not_a_game"))
    assert game.find_game_root() is None
    assert game.find_game_root_for_db() is None


def test_env_valid_wins(isolated_config, monkeypatch):
    fake = _fake_game(isolated_config)
    monkeypatch.setenv("BA_GAME", str(fake))
    assert game.find_game_root() == fake


# --------------------------------------------------------------------------- #
# unity_locate：Hub 配置发现（正控：固定兜底清空仍成立）
# --------------------------------------------------------------------------- #

def test_unity_hub_secondary_install_path(isolated_config, monkeypatch):
    hub_root = isolated_config / "UnityEditors"
    exe = hub_root / "6000.3.24f1" / "Editor" / "Unity.exe"
    exe.parent.mkdir(parents=True)
    exe.write_bytes(b"x")
    appdata = isolated_config / "appdata"
    (appdata / "UnityHub").mkdir(parents=True)
    (appdata / "UnityHub" / "secondaryInstallPath.json").write_text(
        json.dumps(str(hub_root)), encoding="utf-8")
    monkeypatch.setenv("APPDATA", str(appdata))
    monkeypatch.delenv("BA_UNITY_EDITOR", raising=False)
    monkeypatch.delenv("UNITBUILD_UNITY_EXE", raising=False)
    monkeypatch.setattr(unity_locate, "LEGACY_UNITY_CANDIDATES", ())
    monkeypatch.setenv("ProgramFiles", str(isolated_config / "pf_empty"))
    monkeypatch.setenv("ProgramFiles(x86)", str(isolated_config / "pf86_empty"))
    assert unity_locate.find_unity_editor() == exe


def test_unity_env_override(isolated_config, monkeypatch):
    exe = isolated_config / "myunity" / "Editor" / "Unity.exe"
    exe.parent.mkdir(parents=True)
    exe.write_bytes(b"x")
    monkeypatch.setenv("BA_UNITY_EDITOR", str(exe))
    assert unity_locate.find_unity_editor() == exe
    monkeypatch.setenv("BA_UNITY_EDITOR", str(isolated_config / "missing.exe"))
    assert unity_locate.find_unity_editor() is None  # 严格


# --------------------------------------------------------------------------- #
# 提取器：exported_project / find_blender / game_root 复用内核
# --------------------------------------------------------------------------- #

@pytest.fixture()
def ba_extract():
    if not (EXTRACTOR / "ba_extract.py").is_file():
        pytest.skip("提取器目录不在（独立仓布局）")
    sys.path.insert(0, str(EXTRACTOR))
    try:
        import ba_extract as mod
        yield mod
    finally:
        sys.path.remove(str(EXTRACTOR))


def test_exported_project_relative_glob(ba_extract, isolated_config, monkeypatch):
    ws = isolated_config / "任意工作区名"
    proj = ws / "参考件" / "Broken Arrow Assets v9.9" / "ExportedProject"
    (proj / "Assets" / "Resources_moved" / "ModelPrefabs").mkdir(parents=True)
    monkeypatch.setattr(ba_extract, "HERE", ws / "断箭模型提取器")
    monkeypatch.delenv("BA_EXPORTED_PROJECT", raising=False)
    monkeypatch.setenv("BA_NO_ANIM_FIX", "1")
    assert ba_extract.exported_project() == proj


def test_exported_project_no_machine_default(ba_extract, isolated_config, monkeypatch):
    """正控：空工作区 ⇒ None（旧开发机绝对路径默认已删）。"""
    ws = isolated_config / "empty_ws"
    ws.mkdir()
    monkeypatch.setattr(ba_extract, "HERE", ws / "断箭模型提取器")
    monkeypatch.delenv("BA_EXPORTED_PROJECT", raising=False)
    assert ba_extract.exported_project() is None


def test_find_blender_via_path(ba_extract, isolated_config, monkeypatch):
    bindir = isolated_config / "bin"
    bindir.mkdir()
    (bindir / "blender.exe").write_bytes(b"x")
    monkeypatch.delenv("BA_BLENDER", raising=False)
    monkeypatch.setenv("PATH", str(bindir) + os.pathsep + os.environ.get("PATH", ""))
    monkeypatch.setenv("ProgramFiles", str(isolated_config / "pf_empty"))
    monkeypatch.setenv("ProgramFiles(x86)", str(isolated_config / "pf86_empty"))
    assert ba_extract.find_blender() == bindir / "blender.exe"


def test_find_blender_program_files_glob(ba_extract, isolated_config, monkeypatch):
    pf = isolated_config / "pf"
    exe = pf / "Blender Foundation" / "Blender 4.2" / "blender.exe"
    exe.parent.mkdir(parents=True)
    exe.write_bytes(b"x")
    monkeypatch.delenv("BA_BLENDER", raising=False)
    monkeypatch.setenv("PATH", str(isolated_config / "empty_bin"))
    monkeypatch.setenv("ProgramFiles", str(pf))
    monkeypatch.setenv("ProgramFiles(x86)", str(isolated_config / "pf86_empty"))
    assert ba_extract.find_blender() == exe


def test_game_root_reuses_kernel_discovery(ba_extract, isolated_config, monkeypatch):
    """正控：提取器固定默认清空＋无 BA_GAME ⇒ 仍靠内核 Steam 发现找到真游戏。"""
    if not game.steam_install_paths():
        pytest.skip("本机没有 Steam 注册表项")
    monkeypatch.setattr(ba_extract, "DEFAULT_GAME", isolated_config / "not_there")
    root = ba_extract.game_root(None)
    assert root is not None
    assert (root / "BrokenArrow.exe").is_file()