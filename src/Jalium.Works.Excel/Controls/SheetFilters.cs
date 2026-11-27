using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class FilterTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Guid _sheetId;
        private WorksheetFilter? _applied;
        private bool _open, _active, _includeBlank, _secondEnabled, _matchAll = true;
        private int _mode, _firstOperator, _secondOperator;
        private string _range = "", _column = "", _values = "", _first = "", _second = "", _status = "", _summary = "";

        internal FilterTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => owner.ActiveSheet is not null);
            UseSelection = new(CaptureSelection, () => owner._grid is not null);
            Apply = new(ApplyFilter, () => owner.CanEdit);
            RemoveColumn = new(ClearColumn, () => owner.CanEdit && _applied is { Columns.IsEmpty: false });
            Clear = new(ClearFilter, () => owner.CanEdit && _applied is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Apply { get; }
        public WorksCommand RemoveColumn { get; }
        public WorksCommand Clear { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public bool IsActive { get => _active; private set => Set(ref _active, value); }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool CanWrite => _owner.CanEdit;
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Range { get => _range; set { if (Set(ref _range, value)) Status = ""; } }
        public string Column
        {
            get => _column;
            set
            {
                if (!Set(ref _column, value)) return;
                Status = "";
                if (TryColumn(value, out int column))
                    LoadColumn(column);
            }
        }
        public int Mode
        {
            get => _mode;
            set
            {
                if (!Set(ref _mode, value)) return;
                Notify(nameof(ValuesVisibility));
                Notify(nameof(ComparisonVisibility));
                Status = "";
            }
        }
        public Visibility ValuesVisibility => UiState.Visible(Mode == 0);
        public Visibility ComparisonVisibility => UiState.Visible(Mode == 1);
        public string Values { get => _values; set { if (Set(ref _values, value)) Status = ""; } }
        public bool IncludeBlank { get => _includeBlank; set => Set(ref _includeBlank, value); }
        public int FirstOperator { get => _firstOperator; set => Set(ref _firstOperator, value); }
        public int SecondOperator { get => _secondOperator; set => Set(ref _secondOperator, value); }
        public string First { get => _first; set => Set(ref _first, value); }
        public string Second { get => _second; set => Set(ref _second, value); }
        public bool MatchAll { get => _matchAll; set => Set(ref _matchAll, value); }
        public bool SecondEnabled
        {
            get => _secondEnabled;
            set { if (Set(ref _secondEnabled, value)) Notify(nameof(SecondVisibility)); }
        }
        public Visibility SecondVisibility => UiState.Visible(SecondEnabled);

        internal void Close() => IsOpen = false;

        internal void UpdateCommands()
        {
            Toggle.Requery();
            UseSelection.Requery();
            Apply.Requery();
            RemoveColumn.Requery();
            Clear.Requery();
            Notify(nameof(CanWrite));
        }

        internal void Refresh()
        {
            if (_owner.ActiveSheet is not { } sheet) return;
            var filter = sheet.AutoFilter;
            bool changedSheet = _sheetId != sheet.Id;
            bool changedFilter = !ReferenceEquals(_applied, filter);
            _sheetId = sheet.Id;
            _applied = filter;
            if (IsOpen && (changedSheet || changedFilter))
            {
                if (filter is null)
                {
                    CaptureSelection();
                }
                else
                {
                    Range = filter.Range.ToString();
                    if (changedSheet || !TryColumn(Column, out int column) || column < filter.Range.Left || column > filter.Range.Right)
                        Column = CellAddress.ColumnLabel(filter.Columns.IsEmpty ? filter.Range.Left : filter.Range.Left + filter.Columns[0].Column);
                    if (TryColumn(Column, out column))
                        LoadColumn(column);
                }
            }
            IsActive = filter is { Columns.IsEmpty: false };
            Summary = Describe(sheet, filter);
            UpdateCommands();
        }

        private string Describe(Worksheet sheet, WorksheetFilter? filter)
        {
            if (filter is null) return "首行作为表头";
            var projection = _owner._calculation?.GetRowVisibility(sheet.Id) ?? WorksheetRowVisibility.All;
            if (!projection.IsComplete) return "筛选超出计算预算";
            int rows = filter.Range.Bottom - filter.Range.Top;
            if (filter.Columns.IsEmpty) return $"{rows:N0} 行数据 · 无筛选条件";
            var columns = string.Join("、", filter.Columns.OrderBy(column => column.Column).Take(8)
                .Select(column => CellAddress.ColumnLabel(filter.Range.Left + column.Column)));
            if (filter.Columns.Length > 8) columns += "…";
            return $"{rows - projection.FilteredRows.Length:N0} / {rows:N0} 行符合条件 · {columns} 列";
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); return; }
            _owner._tools.SortOpen = false;
            _owner._tools.Names.Close();
            _owner._tools.Validation.Close();
            _owner._tools.Conditions.Close();
            _owner._tools.Tables.Close();
            _owner._tools.Print.Close();
            _owner._tools.Cleanup.Close();
            _owner._tools.Charts.Close();
            _owner._tools.Sparklines.Close();
            _owner._tools.Notes.Close();
            _owner._tools.Audit.Close();
            _owner._tools.Outline.Close();
            IsOpen = true;
            Refresh();
            if (_applied is { } filter)
            {
                Range = filter.Range.ToString();
                int first = filter.Columns.IsEmpty ? filter.Range.Left : filter.Range.Left + filter.Columns[0].Column;
                Column = CellAddress.ColumnLabel(first);
                LoadColumn(first);
            }
            else CaptureSelection();
        }

        private void CaptureSelection()
        {
            if (_owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet) return;
            var range = grid.Selection;
            if (range.Count == 1 && !sheet.Cells.IsEmpty)
                range = new CellRange(new CellAddress(sheet.Cells.Keys.Min(cell => cell.Row), sheet.Cells.Keys.Min(cell => cell.Column)),
                    new CellAddress(sheet.Cells.Keys.Max(cell => cell.Row), sheet.Cells.Keys.Max(cell => cell.Column)));
            Range = range.ToString();
            Column = CellAddress.ColumnLabel(range.Left);
            LoadColumn(range.Left);
        }

        private void LoadColumn(int column)
        {
            var criteria = _applied is { } filter && TryRange(Range, out var area) && filter.Range == area
                ? filter.Columns.FirstOrDefault(item => filter.Range.Left + item.Column == column)?.Criteria : null;
            Mode = criteria is WorksheetComparisonFilter ? 1 : 0;
            Values = criteria is WorksheetValueFilter values ? string.Join(Environment.NewLine, values.Values) : "";
            IncludeBlank = criteria is WorksheetValueFilter { IncludeBlank: true };
            var comparisons = (criteria as WorksheetComparisonFilter)?.Comparisons ?? [];
            First = comparisons.IsEmpty ? "" : comparisons[0].Value;
            FirstOperator = comparisons.IsEmpty ? (int)WorksheetFilterOperator.Equal : (int)comparisons[0].Operator;
            SecondEnabled = comparisons.Length > 1;
            Second = SecondEnabled ? comparisons[1].Value : "";
            SecondOperator = SecondEnabled ? (int)comparisons[1].Operator : (int)WorksheetFilterOperator.Equal;
            MatchAll = criteria is not WorksheetComparisonFilter { MatchAll: false };
        }

        private void ApplyFilter()
        {
            _owner.CommitPendingInput();
            if (_owner.ActiveSheet is not { } sheet) return;
            if (!TryRange(Range, out var range) || range.Top == range.Bottom)
            {
                Status = "请选择包含表头和数据的区域，例如 A1:D20。";
                return;
            }
            if (!TryColumn(Column, out int absolute) || absolute < range.Left || absolute > range.Right)
            {
                Status = "请输入区域内的列字母，例如 B。";
                return;
            }

            WorksheetFilterCriteria criteria;
            if (Mode == 0)
            {
                var values = Values.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
                if (values.IsEmpty && !IncludeBlank)
                {
                    Status = "请输入匹配值或勾选空白单元格。";
                    return;
                }
                criteria = new WorksheetValueFilter(values, IncludeBlank);
            }
            else
            {
                var first = new WorksheetFilterComparison((WorksheetFilterOperator)FirstOperator, First);
                ImmutableArray<WorksheetFilterComparison> rules = SecondEnabled
                    ? [first, new((WorksheetFilterOperator)SecondOperator, Second)] : [first];
                criteria = new WorksheetComparisonFilter(rules, MatchAll);
            }
            int column = absolute - range.Left;
            var columns = sheet.AutoFilter is { } existing && existing.Range == range
                ? existing.Columns.Where(item => item.Column != column) : [];
            var result = new WorksheetFilter(range, columns.Append(new WorksheetFilterColumn(column, criteria))
                .OrderBy(item => item.Column).ToImmutableArray());
            if (_owner.Execute(new SetWorksheetFilter(sheet.Id, result))) Refresh();
        }

        private void ClearColumn()
        {
            _owner.CommitPendingInput();
            if (_owner.ActiveSheet is not { AutoFilter: { } filter } sheet || !TryColumn(Column, out int absolute)) return;
            var columns = filter.Columns.Where(item => filter.Range.Left + item.Column != absolute).ToImmutableArray();
            if (_owner.Execute(new SetWorksheetFilter(sheet.Id, filter with { Columns = columns }))) Refresh();
        }

        private void ClearFilter()
        {
            _owner.CommitPendingInput();
            if (_owner.ActiveSheet is { } sheet && _owner.Execute(new SetWorksheetFilter(sheet.Id, null))) Refresh();
        }

        private static bool TryColumn(string value, out int column)
        {
            value = value.Trim();
            column = -1;
            if (value.Length is < 1 or > 3 || !value.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z') ||
                !CellAddress.TryParse(value + "1", out var address)) return false;
            column = address.Column;
            return true;
        }

        private static bool TryRange(string value, out CellRange range)
        {
            var terms = value.Split(':', 2);
            range = default;
            if (terms.Length != 2 || !CellAddress.TryParse(terms[0], out var first) || !CellAddress.TryParse(terms[1], out var last))
                return false;
            range = new CellRange(new CellAddress(Math.Min(first.Row, last.Row), Math.Min(first.Column, last.Column)),
                new CellAddress(Math.Max(first.Row, last.Row), Math.Max(first.Column, last.Column)));
            return true;
        }
    }
}
