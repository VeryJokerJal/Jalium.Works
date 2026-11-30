using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class TableTools : Bindable
    {
        private static readonly string[] Styles = ["TableStyleMedium2", "TableStyleMedium4", "TableStyleMedium7", "TableStyleDark1"];
        private static readonly WorkbookTableTotalsFunction[] Totals =
        [
            WorkbookTableTotalsFunction.None, WorkbookTableTotalsFunction.Sum, WorkbookTableTotalsFunction.Average,
            WorkbookTableTotalsFunction.Count, WorkbookTableTotalsFunction.Min, WorkbookTableTotalsFunction.Max
        ];

        private readonly ExcelEditor _owner;
        private WorkbookTable? _table;
        private CellRange _selection;
        private Guid _sheetId;
        private int _columnIndex = -1, _styleIndex, _totalsIndex;
        private bool _open, _showTotals, _bands = true;
        private string _range = "", _name = "", _title = "", _formula = "", _status = "";

        public WorksCommand Toggle { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Convert { get; }

        internal TableTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => _owner.ActiveSheet is not null);
            Apply = new(Save, () => CanEdit);
            Convert = new(ConvertTable, () => CanEdit && _table is not null);
        }

        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility TableVisibility => UiState.Visible(_table is not null);
        public Visibility TotalsVisibility => UiState.Visible(_table is not null && ShowTotals);
        public bool CanEdit => _owner.CanEdit && _sheetId != Guid.Empty;
        public string Range { get => _range; private set => Set(ref _range, value); }
        public string Name { get => _name; set => Set(ref _name, value); }
        public string ColumnTitle { get => _title; set => Set(ref _title, value); }
        public string CalculatedFormula { get => _formula; set => Set(ref _formula, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public int StyleIndex { get => _styleIndex; set => Set(ref _styleIndex, value); }
        public int TotalsIndex { get => _totalsIndex; set => Set(ref _totalsIndex, value); }
        public bool BandedRows { get => _bands; set => Set(ref _bands, value); }
        public bool ShowTotals { get => _showTotals; set { if (Set(ref _showTotals, value)) Notify(nameof(TotalsVisibility)); } }
        public string Heading => _table is null ? "创建结构化表格" : "表格设置";
        public string ApplyLabel => _table is null ? "创建表格" : "应用设置";
        public string ColumnLabel => _table is null ? "" : $"列 {CellAddress.ColumnLabel(_table.Range.Left + _columnIndex)}";

        internal void Refresh(Worksheet sheet, CellAddress anchor, CellRange selection)
        {
            if (!IsOpen) return;
            var table = sheet.Tables.FirstOrDefault(item => item.Range.Contains(anchor));
            int columnIndex = table is null ? -1 : anchor.Column - table.Range.Left;
            if (_sheetId == sheet.Id && ReferenceEquals(table, _table) && columnIndex == _columnIndex &&
                (table is not null || _selection == selection))
                return;
            _sheetId = sheet.Id;
            _selection = selection;
            _table = table;
            _columnIndex = columnIndex;
            var target = table?.Range ?? SelectedTableRange(selection);
            Range = target.ToString();
            Name = table?.Name ?? SuggestName();
            var style = table?.Style ?? new WorkbookTableStyle();
            StyleIndex = Array.IndexOf(Styles, style.Name);
            BandedRows = style.RowStripes;
            ShowTotals = table?.HasTotalsRow == true;
            var column = columnIndex >= 0 ? table!.Columns[columnIndex] : null;
            ColumnTitle = column?.Title ?? "";
            CalculatedFormula = column?.CalculatedFormula ?? "";
            TotalsIndex = Array.IndexOf(Totals, column?.TotalsFunction ?? WorkbookTableTotalsFunction.None);
            Status = "";
            Notify(nameof(Heading));
            Notify(nameof(ApplyLabel));
            Notify(nameof(ColumnLabel));
            Notify(nameof(TableVisibility));
            Notify(nameof(TotalsVisibility));
            RefreshCommands();
        }

        internal void RefreshCommands()
        {
            Notify(nameof(CanEdit));
            Toggle.Requery();
            Apply.Requery();
            Convert.Requery();
        }

        internal void Close() => IsOpen = false;

        private void TogglePanel()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet) return;
            _owner.CommitPendingInput();
            _owner._tools.SortOpen = false;
            _owner._tools.Names.Close();
            _owner._tools.Pivots.Close();
            _owner._tools.Validation.Close();
            _owner._tools.Conditions.Close();
            _owner._tools.Filters.Close();
            _owner._tools.Print.Close();
            _owner._tools.Cleanup.Close();
            _owner._tools.Charts.Close();
            _owner._tools.Sparklines.Close();
            _owner._tools.CloseAnnotations();
            _owner._tools.Audit.Close();
            _owner._tools.Outline.Close();
            _sheetId = Guid.Empty;
            IsOpen = true;
            Refresh(sheet, grid.Anchor, grid.Selection);
        }

        private void Save()
        {
            if (!CanEdit || _owner.ActiveSheet is not { } sheet) return;
            _owner.CommitPendingInput();
            var name = Name.Trim();
            if (name.Length == 0) { Status = "请输入表格名称。"; return; }
            var current = _table;
            var style = current?.Style ?? new WorkbookTableStyle();
            style = style with { Name = StyleIndex >= 0 && StyleIndex < Styles.Length ? Styles[StyleIndex] : style.Name, RowStripes = BandedRows };
            var range = current?.Range ?? SelectedTableRange(_selection);
            int last = range.Bottom + (ShowTotals ? 1 : 0) - (current?.HasTotalsRow == true ? 1 : 0);
            if (last >= CellAddress.RowCount) { Status = "工作表末行没有可用的汇总行。"; return; }
            if (range.Right - range.Left + 1 > 512) { Status = "一次可创建至多 512 列。"; return; }
            range = new CellRange(range.Start, new CellAddress(last, range.Right));
            var columns = current?.Columns ?? CreateColumns(sheet, range);
            if (current is not null)
            {
                var column = columns[_columnIndex];
                string title = ColumnTitle.Trim(), formula = CalculatedFormula.Trim();
                if (title.Length == 0) { Status = "请输入列标题。"; return; }
                if (formula.Length > 0 && (formula[0] != '=' || formula.Length == 1))
                {
                    Status = "计算列公式应以等号开头。";
                    return;
                }
                var totals = ShowTotals && TotalsIndex >= 0 && TotalsIndex < Totals.Length ? Totals[TotalsIndex] : column.TotalsFunction;
                columns = columns.SetItem(_columnIndex, column with
                {
                    Title = title, CalculatedFormula = formula.Length == 0 ? null : formula, TotalsFunction = totals,
                    TotalsFormula = totals == WorkbookTableTotalsFunction.Custom ? column.TotalsFormula : null,
                    TotalsLabel = totals == WorkbookTableTotalsFunction.None ? column.TotalsLabel : null
                });
            }
            else if (ShowTotals)
                columns = columns.SetItem(0, columns[0] with { TotalsLabel = "合计" });
            var proposed = new WorkbookTable(current?.Id ?? Guid.NewGuid(), name, range, columns, ShowTotals, style)
            {
                FilterColumns = current?.FilterColumns ?? [],
                ShowFilterButtons = current?.ShowFilterButtons ?? true,
                SortState = current?.SortState
            };
            if (current == proposed) { Status = "表格设置已保存。"; return; }
            Status = _owner.Execute(new SetWorkbookTable(sheet.Id, proposed))
                ? current is null ? "已创建表格。" : "已应用表格设置。"
                : "请检查名称、范围及列设置。";
        }

        private void ConvertTable()
        {
            if (!CanEdit || _owner.ActiveSheet is not { } sheet || _table is not { } table) return;
            _owner.CommitPendingInput();
            Status = _owner.Execute(new ConvertWorkbookTableToRange(sheet.Id, table.Id))
                ? "已转换为区域，保留当前数据和样式。" : "当前表格无法转换。";
        }

        private string SuggestName()
        {
            var names = (_owner._workbook?.Sheets.SelectMany(sheet => sheet.Tables).Select(table => table.Name) ?? [])
                .Concat(_owner._workbook?.DefinedNames.Select(name => name.Name) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int index = 1; ; index++)
                if (!names.Contains($"Table{index}")) return $"Table{index}";
        }

        private static CellRange SelectedTableRange(CellRange selection)
            => new(new CellAddress(selection.Top, selection.Left),
                new CellAddress(Math.Min(CellAddress.RowCount - 1, Math.Max(selection.Top + 1, selection.Bottom)), selection.Right));

        private static ImmutableArray<WorkbookTableColumn> CreateColumns(Worksheet sheet, CellRange range)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var columns = ImmutableArray.CreateBuilder<WorkbookTableColumn>(range.Right - range.Left + 1);
            for (int index = range.Left; index <= range.Right; index++)
            {
                var address = new CellAddress(range.Top, index);
                string? title = sheet.Cells.GetValueOrDefault(address) is { IsFormula: false } cell ? cell.Input.Trim() : null;
                if (string.IsNullOrWhiteSpace(title) || title.Length > 240 || title.Any(char.IsControl))
                    title = $"列{index - range.Left + 1}";
                var unique = title;
                for (int suffix = 2; !used.Add(unique); suffix++) unique = title + " " + suffix;
                columns.Add(new WorkbookTableColumn(unique));
            }
            return columns.MoveToImmutable();
        }
    }
}
