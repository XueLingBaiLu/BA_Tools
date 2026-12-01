"""启动器「venv 跨机搬迁修复」的模块级测试。

背景（2026-12-01 B 机实测）：整份 clone 含 A 机建的 .venv，pyvenv.cfg home 指 A 机
profile ⇒ B 机 trampoline 报 os error 2。修复＝找本机同 minor 解释器＋原子重写 home。
正控尺子（能红）：_work/launcher-fix/red_control.py —— 残 home 下旧启动器落 trampoline。
"""
import importlib.util
import sys
from importlib.machinery import SourceFileLoader
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parents[1]
_loader = SourceFileLoader("ba_launcher", str(REPO / "断箭数据侧工具.pyw"))
_spec = importlib.util.spec_from_loader("ba_launcher", _loader)
launcher = importlib.util.module_from_spec(_spec)
_loader.exec_module(launcher)

BAD_HOME = r"Z:\nonexistent-machine\uv\python\cpython-3.12-windows-x86_64-none"


@pytest.fixture()
def repo(tmp_path):
    (tmp_path / "src" / "ba_mod_maker").mkdir(parents=True)
    (tmp_path / ".venv").mkdir()
    return tmp_path


@pytest.fixture()
def no_user_uv(tmp_path, monkeypatch):
    """把本机 uv 候选位指到空目录，排除真实 %APPDATA% 干扰。"""
    for var in ("APPDATA", "LOCALAPPDATA"):
        d = tmp_path / ("empty_" + var)
        d.mkdir()
        monkeypatch.setenv(var, str(d))


def write_cfg(repo, home=BAD_HOME, ver_line="version_info = 3.12"):
    cfg = repo / ".venv" / "pyvenv.cfg"
    cfg.write_text(
        f"home = {home}\nimplementation = CPython\n{ver_line}\n"
        "uv = 0.12.19\nprompt = ba-mod-maker\n",
        encoding="utf-8",
    )
    return cfg


def make_interp(root, name="cpython-3.12.14-windows-x86_64-none", dll="python312.dll"):
    d = root / name
    d.mkdir(parents=True)
    for f in ("python.exe", "pythonw.exe", dll):
        (d / f).write_bytes(b"stub")
    return d


def test_repair_rewrites_home_to_vendor(repo, no_user_uv):
    write_cfg(repo)
    interp = make_interp(repo / "_vendor" / "python")
    base = launcher.repair_relocated_venv(repo, repo / ".venv", probe=False)
    assert base == interp
    vals = launcher._cfg_values(repo / ".venv")
    assert vals["home"] == str(interp)
    assert vals["uv"] == "0.12.19"  # 其余行原样
    assert vals["prompt"] == "ba-mod-maker"


def test_repair_prefers_user_uv_and_newer_patch(repo, tmp_path, monkeypatch):
    appdata = tmp_path / "appdata"
    monkeypatch.setenv("APPDATA", str(appdata))
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path / "empty_local"))
    newer = make_interp(appdata / "uv" / "python", name="cpython-3.12.15-windows-x86_64-none")
    make_interp(repo / "_vendor" / "python")  # 3.12.14
    write_cfg(repo)
    assert launcher.repair_relocated_venv(repo, repo / ".venv", probe=False) == newer


def test_repair_no_candidate_keeps_cfg(repo, no_user_uv):
    cfg = write_cfg(repo)
    before = cfg.read_text(encoding="utf-8")
    assert launcher.repair_relocated_venv(repo, repo / ".venv", probe=False) is None
    assert cfg.read_text(encoding="utf-8") == before


def test_repair_wrong_minor_rejected(repo, no_user_uv):
    make_interp(repo / "_vendor" / "python", name="cpython-3.13.1-windows-x86_64-none",
                dll="python313.dll")
    write_cfg(repo)
    assert launcher.repair_relocated_venv(repo, repo / ".venv", probe=False) is None


def test_repair_missing_dll_rejected(repo, no_user_uv):
    d = repo / "_vendor" / "python" / "cpython-3.12.14-windows-x86_64-none"
    d.mkdir(parents=True)
    (d / "python.exe").write_bytes(b"stub")
    (d / "pythonw.exe").write_bytes(b"stub")  # 缺 python312.dll
    write_cfg(repo)
    assert launcher.repair_relocated_venv(repo, repo / ".venv", probe=False) is None


def test_repair_plain_venv_cfg_version_key(repo, no_user_uv):
    write_cfg(repo, ver_line="version = 3.12.14")
    interp = make_interp(repo / "_vendor" / "python")
    assert launcher.repair_relocated_venv(repo, repo / ".venv", probe=False) == interp


def test_base_pythonw_valid_home_unchanged(repo):
    interp = make_interp(repo / "somewhere")
    write_cfg(repo, home=str(interp))
    assert launcher.base_pythonw(repo / ".venv") == interp / "pythonw.exe"


def test_probe_real_interpreter():
    minor = f"{sys.version_info.major}.{sys.version_info.minor}"
    assert launcher._probe_python(Path(sys.executable), minor) is True
    assert launcher._probe_python(Path(sys.executable), "9.99") is False


def test_main_test_mode_repairs_and_would_green(repo, no_user_uv, monkeypatch, capsys):
    interp = make_interp(repo / "_vendor" / "python")
    write_cfg(repo)
    monkeypatch.setattr(launcher, "HERE", repo)
    monkeypatch.setattr(launcher, "_probe_python", lambda exe, minor: True)
    monkeypatch.setenv("ASSET_MANAGER_TEST", "1")
    assert launcher.main() == 0
    out = capsys.readouterr().out
    assert f"WOULD={interp / 'pythonw.exe'}" in out
    assert "single_proc=True" in out


def test_main_test_mode_no_candidate_fails_with_guidance(repo, no_user_uv, monkeypatch):
    write_cfg(repo)
    monkeypatch.setattr(launcher, "HERE", repo)
    monkeypatch.setenv("ASSET_MANAGER_TEST", "1")
    msgs = []
    monkeypatch.setattr(launcher, "fail", msgs.append)
    assert launcher.main() == 1
    assert msgs and "uv sync --all-extras" in msgs[0] and BAD_HOME in msgs[0]