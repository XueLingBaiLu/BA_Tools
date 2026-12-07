"""步兵编成台那一块「🚚 运输（能搭载本班）」的控件 —— **只读**，一行 = 一台能搭载本班的载具。

用户口径（2026-12-07，编成台截图，PTRK Kornet = `Units#459`）：
「需要在步兵的编成台也显示哪些载具能搭载该步兵」

取数与方向全在 `app/viewmodel/bench_transport.py::carrier_lines`（零 Qt）：
方向与载具那一块**正好相反**（那边一行 = 一条配对的「被运方」，这边一行 = 那条配对的「载具」）。

## 为什么这一块没有 ＋ / ✕ / ⧉

载具那一块（`TransportBench`）是**编辑**面：＋ 插一条配对、✕ 删一条配对、⧉ 复制被运方那条 `SA`。
步兵这边用户要的是**看**：谁装得下我。所以：

- 不给 ＋：加一条配对等于"让某台未知的车装本班"，那件事在**载具**的编成台上做才是对的落点
  （`TransportAvailabilities.UnitId` 是载具）；
- 不给 ✕：删配对会让**另一台车**的编成台少一行，从这里删等于遥控别人那一页；
- 点整行照旧发 `row_selected`：右栏换成那条配对行的三列（那里能一路点到载具单位）。
"""

from __future__ import annotations

from PySide6.QtCore import Signal
from PySide6.QtWidgets import QVBoxLayout, QWidget

from ba_mod_maker.app.theme.tokens import TOKENS
from ba_mod_maker.app.viewmodel import bench_transport as vm
from ba_mod_maker.app.viewmodel.bench_transport import CarrierLine
from ba_mod_maker.app.widgets.bench_kit import BenchEmpty, BenchRow, BenchSection, id_badge_text
from ba_mod_maker.app.widgets.detach import detach

#: 抬头（编号由 `bench_page._number_sections` 按位置现生成）。
TITLE = "🚚 运输（能搭载本班）"
#: 灰字只留表名（用户 2026-12-02：「多余的说明文字…全部去掉」）。
HINT = vm.TABLE

#: 还没选中单位时那句灰字。
NOT_IN_EDITOR = "还没有选中单位 —— 选中一个单位之后这里画出能搭载它的载具"

#: 行尾 value 那一格的字 —— 与载具那一块同一条口径：一行 = 一条配对。
ROW_VALUE = "1 行"


class CarrierBench(QWidget):
    """只读的一排：一行 = 一条「某载具能搭载本班」的配对。"""

    #: (表名, 行 Id) —— 点整行发它，右栏换成这条配对行的全部列
    row_selected = Signal(str, int)
    #: 一句人话（这一层目前只在没有 context 时用得上；签名与别的块一致）
    status_message = Signal(str)

    def __init__(self, parent: QWidget | None = None) -> None:
        super().__init__(parent)
        self._context = None
        self._store = None
        self._lines: tuple[CarrierLine, ...] = ()
        self._rows: list[tuple[CarrierLine, BenchRow]] = []
        self._body_widgets: list[QWidget] = []

        root = QVBoxLayout(self)
        root.setContentsMargins(0, 0, 0, 0)
        root.setSpacing(TOKENS.spacing.xs)

        self._section = BenchSection(TITLE, HINT)
        root.addWidget(self._section)
        self.refresh()

    # ------------------------------------------------------------------ #
    # 装配接口（与别的块同一套：set_context / set_icons / refresh / reload_values）
    # ------------------------------------------------------------------ #

    def set_context(self, context) -> None:
        self._context = context
        self.refresh()

    def set_icons(self, store) -> None:
        """这一块**不画图标** —— 只保存，装配接口保持一致。"""
        self._store = store

    def refresh(self) -> None:
        """按当前数据重画（**幂等**）。"""
        self._clear_body()
        self._rows.clear()
        context = self._context
        if context is None:
            self._lines = ()
            self._add_body(BenchEmpty(NOT_IN_EDITOR))
            return
        for table in (vm.TABLE, vm.SPEC_AVAIL_TABLE, vm.UNITS_TABLE, vm.SPECIALIZATIONS_TABLE):
            context.data.invalidate(table)
        self._lines = vm.carrier_lines(context.data, context.unit_id)
        if not self._lines:
            self._add_body(BenchEmpty(vm.carrier_empty_text(context.unit_id)))
            return
        for line in self._lines:
            row = BenchRow(
                name=line.carrier_text,
                detail=line.detail_text,
                value=ROW_VALUE,
                # 徽章写的是**这一行说的是谁** —— 载具那个单位（不是配对行自己的 Id）：
                # 与载具那一块写被运单位、② 弹药行写 Ammunitions 同一条口径。
                id_text=id_badge_text(line.carrier_id),
                # ❗ 只读：行尾那颗 ✕ 不许出现（删配对的落点在**载具**那一页）。
                removable=False,
            )
            # 载员数是**提示**，不占行上的位置（班人数涨过载员会被不变量报出来，
            # 这里让人能就地对一下数字）。
            row.setToolTip(
                f"{line.carrier_text}（{vm.UNITS_TABLE} #{line.carrier_id}）· "
                f"载员 {line.seats} 人 · 配对行 {vm.TABLE} #{line.row_id}"
            )
            row.activated.connect(lambda line=line: self._on_clicked(line))
            self._add_body(row)
            self._rows.append((line, row))

    def reload_values(self) -> None:
        """**就地**换字，不重建控件（用户提过几回的那条：「别闪一下」）。"""
        context = self._context
        if context is None or not self._rows:
            return
        for table in (vm.TABLE, vm.SPEC_AVAIL_TABLE, vm.UNITS_TABLE, vm.SPECIALIZATIONS_TABLE):
            context.data.invalidate(table)
        lines = vm.carrier_lines(context.data, context.unit_id)
        if [line.row_id for line in lines] != [line.row_id for line, _row in self._rows]:
            self.refresh()
            return
        widgets = [row for _line, row in self._rows]
        self._rows = []
        for line, row in zip(lines, widgets, strict=True):
            row.set_name(line.carrier_text)
            row.set_detail(line.detail_text)
            row.set_id_text(id_badge_text(line.carrier_id))
            row.setToolTip(
                f"{line.carrier_text}（{vm.UNITS_TABLE} #{line.carrier_id}）· "
                f"载员 {line.seats} 人 · 配对行 {vm.TABLE} #{line.row_id}"
            )
            self._rows.append((line, row))
        self._lines = lines

    # ------------------------------------------------------------------ #
    # 主体记账
    # ------------------------------------------------------------------ #

    def _add_body(self, widget: QWidget) -> None:
        self._section.body_layout().addWidget(widget)
        self._body_widgets.append(widget)

    def _clear_body(self) -> None:
        layout = self._section.body_layout()
        for widget in self._body_widgets:
            layout.removeWidget(widget)
            detach(widget)
        self._body_widgets.clear()

    # ------------------------------------------------------------------ #
    # 读数（测试用 —— 钉控件里这一份状态，不现算）
    # ------------------------------------------------------------------ #

    def rows(self) -> tuple[BenchRow, ...]:
        return tuple(row for _line, row in self._rows)

    def lines(self) -> tuple[CarrierLine, ...]:
        return tuple(line for line, _row in self._rows)

    def section(self) -> BenchSection:
        return self._section

    def title(self) -> str:
        return self._section.title_text()

    # ------------------------------------------------------------------ #
    # 内部
    # ------------------------------------------------------------------ #

    def _on_clicked(self, line: CarrierLine) -> None:
        """点整行 = 让右栏画这条配对行的三列（那里能顺着 载具 外键跳到那台车）。"""
        self.row_selected.emit(vm.TABLE, line.row_id)


__all__ = ["HINT", "NOT_IN_EDITOR", "ROW_VALUE", "TITLE", "CarrierBench"]
