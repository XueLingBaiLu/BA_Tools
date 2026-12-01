"""进程完整性等级（Low IL）的解析与产品侧判据。

2026-12-01 用户现场：数据侧工具跑在 **Low IL** 里，导出 `BA_Mod.zip` 到
`<游戏根>/BA_Mod/` 被 Windows 拒（「你没有权限在此位置中保存文件」）。
根因是**程序所在目录带低完整性标签**（工作区从早期低完整性会话继承的），
不是账户权限 —— 所以 `WRITE_PERMISSION_HINT`（以管理员身份运行）对它无效。

这一组钉两件事：
1. `whoami /groups` 的强制标签能被解析成 `LOW` / `MEDIUM`（纯函数级，假输出）；
2. 读不到时返回 None 且**不抛**（诊断信息拿不到不许影响任何流程）。
"""

from __future__ import annotations

import types

from ba_mod_maker.app.diag import log as diag_log

WHOAMI_LOW = (
    "用户名称    XueLingBaiLu\r\n\r\n"
    "组信息\r\n"
    "===============\r\n"
    "Mandatory Label\\Low Mandatory Level 标签   S-1-16-4096\r\n"
)

WHOAMI_MEDIUM = (
    "组信息\r\n"
    "===============\r\n"
    "Mandatory Label\\Medium Mandatory Level 标签   S-1-16-8192\r\n"
)


class _Out:
    def __init__(self, text: str) -> None:
        self.stdout = text.encode("mbcs")


def _fake_run(text: str):
    return lambda *a, **k: _Out(text)


def test_low_token_is_parsed(monkeypatch) -> None:
    monkeypatch.setattr(diag_log, "_integrity", None)
    monkeypatch.setattr(
        diag_log, "subprocess", types.SimpleNamespace(run=_fake_run(WHOAMI_LOW))
    )
    assert diag_log.process_integrity() == "LOW"


def test_medium_token_is_parsed(monkeypatch) -> None:
    monkeypatch.setattr(diag_log, "_integrity", None)
    monkeypatch.setattr(
        diag_log, "subprocess", types.SimpleNamespace(run=_fake_run(WHOAMI_MEDIUM))
    )
    assert diag_log.process_integrity() == "MEDIUM"


def test_unparsable_output_is_none(monkeypatch) -> None:
    monkeypatch.setattr(diag_log, "_integrity", None)
    monkeypatch.setattr(
        diag_log, "subprocess", types.SimpleNamespace(run=_fake_run("没有强制标签\r\n"))
    )
    assert diag_log.process_integrity() is None


def test_whoami_failure_is_none_not_raising(monkeypatch) -> None:
    def boom(*_a, **_k):
        raise OSError("whoami 不在 PATH 上")

    monkeypatch.setattr(diag_log, "_integrity", None)
    monkeypatch.setattr(diag_log, "subprocess", types.SimpleNamespace(run=boom))
    assert diag_log.process_integrity() is None
