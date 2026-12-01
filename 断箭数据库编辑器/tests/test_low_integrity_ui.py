"""低完整性（Low IL）会话的**界面侧判据**：提示一次、且把真修法写在弹窗里。

真实现场（2026-12-01 用户截图）：程序跑在 LOW ⇒ 导出 `BA_Mod.zip` 到
`<游戏根>/BA_Mod/` 被 Windows 拒。产品侧的判据只有一条：**能自己说清为什么、怎么修**，
而且只提示一次（每次保存都弹 = 噪音）。
"""

from __future__ import annotations

from PySide6.QtWidgets import QMessageBox

from ba_mod_maker.app import diag


def test_low_integrity_warning_is_one_shot_and_names_the_real_fix(
    window, monkeypatch
) -> None:
    calls: list[tuple[str, str]] = []
    monkeypatch.setattr(diag, "process_integrity", lambda: "LOW")
    monkeypatch.setattr(
        QMessageBox,
        "warning",
        lambda _parent, title, text: calls.append((title, text)),
    )

    assert window._warn_low_integrity_once("导出 BA_Mod.zip") is True
    assert window._warn_low_integrity_once("导出 BA_Mod.zip") is False
    assert len(calls) == 1

    title, text = calls[0]
    assert "低完整性" in title
    assert "导出 BA_Mod.zip" in text
    # ★ 真修法必须出现：对程序目录 setintegritylevel 成 M；⛔ 不许只叫用户"以管理员运行"。
    assert "setintegritylevel (OI)(CI)M" in text
    assert "管理员" in text and "解决不了" in text


def test_medium_integrity_does_not_warn(window, monkeypatch) -> None:
    """正常（MEDIUM）会话一个框都不许弹 —— 这尺子先能红：上面那条证明会弹。"""
    calls: list[object] = []
    monkeypatch.setattr(diag, "process_integrity", lambda: "MEDIUM")
    monkeypatch.setattr(
        QMessageBox, "warning", lambda *a, **k: calls.append(a)
    )

    assert window._warn_low_integrity_once("保存") is False
    assert calls == []
