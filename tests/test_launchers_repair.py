"""BA_Tools monorepo 级测试：三产品启动器必须同款「venv 跨机搬迁修复」行为。

2026-12-01 根因背景：整份 clone 带着别的机器建的 .venv，pyvenv.cfg home 指原机 profile
⇒ 旧启动器静默退回 uv trampoline ⇒ "entity not found (os error 2)"。三启动器都要自修。
红绿尺子（真探针 e2e）：_work/launcher-fix/verify_monorepo.py。
"""
import importlib.util
from importlib.machinery import SourceFileLoader
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PRODUCTS = [
    ("断箭数据库编辑器", "断箭数据侧工具.pyw"),
    ("断箭资产管理器", "资产管理器.pyw"),
    ("断箭模型提取器", "提取器.pyw"),
]
BAD_HOME = r"Z:\nonexistent-machine\uv\python\cpython-3.12-windows-x86_64-none"
CFG_BODY = "implementation = CPython\nversion_info = 3.12\nuv = 0.12.19\nprompt = ba-mod-maker\n"


def load_launcher(prod, filename):
    path = ROOT / prod / filename
    loader = SourceFileLoader("launcher_" + prod, str(path))
    spec = importlib.util.spec_from_loader(loader.name, loader)
    mod = importlib.util.module_from_spec(spec)
    loader.exec_module(mod)
    return mod


@pytest.fixture(params=PRODUCTS, ids=[p[0] for p in PRODUCTS])
def launcher(request):
    return load_launcher(*request.param)


@pytest.fixture()
def empty_uv_roots(tmp_path, monkeypatch):
    for var in ("APPDATA", "LOCALAPPDATA"):
        d = tmp_path / ("empty_" + var)
        d.mkdir()
        monkeypatch.setenv(var, str(d))


def write_cfg(venv, home=BAD_HOME):
    (venv / "pyvenv.cfg").write_text(f"home = {home}\n" + CFG_BODY, encoding="utf-8")


def read_home(venv):
    for line in (venv / "pyvenv.cfg").read_text(encoding="utf-8").splitlines():
        if line.startswith("home ="):
            return line.split("=", 1)[1].strip()
    return None


def make_interp(root, name="cpython-3.12.14-windows-x86_64-none"):
    d = root / name
    d.mkdir(parents=True)
    for f in ("python.exe", "pythonw.exe", "python312.dll"):
        (d / f).write_bytes(b"stub")
    return d


def make_ws(tmp_path):
    """合成工作区：编辑器仓持残 home venv；产品文件夹持 gui.py（另两启动器的目标）。"""
    ws = tmp_path / "ws"
    editor = ws / "断箭数据库编辑器"
    (editor / "src" / "ba_mod_maker").mkdir(parents=True)
    (editor / ".venv").mkdir()
    write_cfg(editor / ".venv")
    prod = ws / "product"
    prod.mkdir()
    (prod / "gui.py").write_text("# stub\n", encoding="utf-8")
    return ws, editor, prod


def test_repair_rewrites_home(launcher, tmp_path, empty_uv_roots):
    repo = tmp_path / "repo"
    (repo / ".venv").mkdir(parents=True)
    write_cfg(repo / ".venv")
    interp = make_interp(repo / "_vendor" / "python")
    base = launcher.repair_relocated_venv(repo, repo / ".venv", probe=False)
    assert base == interp
    assert read_home(repo / ".venv") == str(interp)


def test_repair_no_candidate_keeps_cfg(launcher, tmp_path, empty_uv_roots):
    repo = tmp_path / "repo"
    (repo / ".venv").mkdir(parents=True)
    write_cfg(repo / ".venv")
    before = (repo / ".venv" / "pyvenv.cfg").read_text(encoding="utf-8")
    assert launcher.repair_relocated_venv(repo, repo / ".venv", probe=False) is None
    assert (repo / ".venv" / "pyvenv.cfg").read_text(encoding="utf-8") == before


def test_main_test_mode_repairs(launcher, tmp_path, monkeypatch, capsys, empty_uv_roots):
    ws, editor, prod = make_ws(tmp_path)
    interp = make_interp(editor / "_vendor" / "python")
    is_editor = launcher.__name__ == "launcher_断箭数据库编辑器"
    monkeypatch.setattr(launcher, "HERE", editor if is_editor else prod)
    monkeypatch.setattr(launcher, "WORKSPACE", ws)
    monkeypatch.setattr(launcher, "_probe_python", lambda exe, minor: True)
    monkeypatch.setenv("ASSET_MANAGER_TEST", "1")
    assert launcher.main() == 0
    out = capsys.readouterr().out
    assert str(interp / "pythonw.exe") in out
    assert "single_proc=True" in out
    assert read_home(editor / ".venv") == str(interp)


def test_main_no_candidate_guidance(launcher, tmp_path, monkeypatch, empty_uv_roots):
    ws, editor, prod = make_ws(tmp_path)
    is_editor = launcher.__name__ == "launcher_断箭数据库编辑器"
    monkeypatch.setattr(launcher, "HERE", editor if is_editor else prod)
    monkeypatch.setattr(launcher, "WORKSPACE", ws)
    monkeypatch.setenv("ASSET_MANAGER_TEST", "1")
    msgs = []
    monkeypatch.setattr(launcher, "fail", msgs.append)
    assert launcher.main() == 1
    assert msgs and "uv sync --all-extras" in msgs[0] and BAD_HOME in msgs[0]