using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class FilterTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Guid _sheetId;
        private Guid? _tableId;
        private ImmutableArray<WorkbookTable> _tables = [];
        private WorksheetFilter? _applied;
        private readonly LatestUiRequest _optionRequest = new();
        private string[] _scopes = ["工作表区域"];
        private FilterDateChoice[] _dateChoices = [];
        private readonly HashSet<WorksheetFilterDateGroup> _selectedDates = [];
        private bool _open, _active, _includeBlank, _secondEnabled, _matchAll = true;
        private int _mode, _firstOperator, _secondOperator, _dateLevel = 1, _rankDirection, _rankUnit;
        private string _range = "", _column = "", _values = "", _first = "", _second = "", _status = "", _summary = "";
        private string _rankCount = "10", _dateStatus = "";

        internal FilterTools(ExcelEditor owner)
        {
            _owner = owner;
            Advanced = new(owner, ToggleAdvancedPanel);
            Toggle = new(TogglePanel, () => owner.ActiveSheet is not null);
            NewView = new(CreateProfile, () => owner.ActiveSheet is not null && _profiles.Count < 64 && _choices.Length < 16);
            ManageView = new(EditProfile, () => IsPersonal);
            RenameView = new(RenameProfile, () => IsPersonal);
            DeleteView = new(DeleteProfile, () => IsPersonal);
            ExitView = new(() => ViewIndex = 0, () => IsPersonal);
            UseSelection = new(CaptureSelection, () => owner._grid is not null && _tableId is null);
            Apply = new(ApplyFilter, () => CanWrite);
            Reapply = new(ReapplyFilters, () => IsActive);
            RemoveColumn = new(ClearColumn, () => CanWrite && _applied is { Columns.IsEmpty: false });
            Clear = new(ClearFilter, () => CanWrite && _applied is not null && (_tableId is null || !_applied.Columns.IsEmpty));
        }

        public WorksCommand Toggle { get; }
        public AdvancedFilterTools Advanced { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Reapply { get; }
        public WorksCommand RemoveColumn { get; }
        public WorksCommand Clear { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public bool IsActive { get => _active; private set { if (Set(ref _active, value)) Notify(nameof(ReapplyVisibility)); } }
        public Visibility ReapplyVisibility => UiState.Visible(IsActive);
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool CanWrite => IsPersonal ? _viewFault.Length == 0 : _owner.CanEdit;
        public string[] Scopes => _scopes;
        public int ScopeIndex
        {
            get => _tableId is { } id ? DocumentValidation.FindIndex(_tables, table => table.Id == id) + 1 : 0;
            set
            {
                if (value < 0 || value > _tables.Length) return;
                Guid? id = value == 0 ? null : _tables[value - 1].Id;
                if (id == _tableId) return;
                _tableId = id;
                Notify(nameof(ScopeIndex));
                Refresh(forceScope: true);
            }
        }
        public bool FixedRange => _tableId is not null;
        public Visibility ScopeVisibility => UiState.Visible(!_tables.IsEmpty);
        public Visibility UseSelectionVisibility => UiState.Visible(!FixedRange);
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Range
        {
            get => _range;
            set { if (Set(ref _range, value)) { Status = ""; RequestOptions(); } }
        }
        public string Column
        {
            get => _column;
            set
            {
                if (!Set(ref _column, value)) return;
                Status = "";
                if (TryColumn(value, out int column))
                    LoadColumn(column);
                else
                    RequestOptions();
            }
        }
        public int Mode
        {
            get => _mode;
            set
            {
                if (value is < 0 or > 5 || !Set(ref _mode, value)) return;
                Notify(nameof(ValuesVisibility));
                Notify(nameof(ComparisonVisibility));
                Notify(nameof(DateVisibility)); Notify(nameof(RankVisibility));
                Notify(nameof(VisualVisibility)); Notify(nameof(DynamicVisibility));
                Status = "";
                RequestOptions();
            }
        }
        public Visibility ValuesVisibility => UiState.Visible(Mode == 0);
        public Visibility ComparisonVisibility => UiState.Visible(Mode == 1);
        public Visibility DateVisibility => UiState.Visible(Mode == 2);
        public Visibility RankVisibility => UiState.Visible(Mode == 3);
        public FilterDateChoice[] DateChoices => _dateChoices;
        public string DateStatus => _dateStatus;
        public int DateLevel
        {
            get => _dateLevel;
            set { if (value is >= 0 and <= 5 && Set(ref _dateLevel, value) && Mode == 2) RequestOptions(); }
        }
        public int RankDirection { get => _rankDirection; set => Set(ref _rankDirection, value); }
        public int RankUnit { get => _rankUnit; set => Set(ref _rankUnit, value); }
        public string RankCount { get => _rankCount; set => Set(ref _rankCount, value); }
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

        internal void Close()
        {
            IsOpen = false;
            _managing = false;
            ConfirmDelete(false);
            Notify(nameof(ManagementVisibility));
            _optionRequest.Cancel();
            Advanced.Close();
        }
        internal void Dispose()
        {
            _optionRequest.Dispose();
            Advanced.Dispose();
        }

        internal void UpdateCommands()
        {
            Toggle.Requery();
            UseSelection.Requery();
            Apply.Requery();
            Reapply.Requery();
            RemoveColumn.Requery();
            Clear.Requery();
            Notify(nameof(CanWrite));
            Notify(nameof(ScopeVisibility));
            Notify(nameof(FixedRange)); Notify(nameof(UseSelectionVisibility));
        }

        internal void Refresh(bool forceScope = false)
        {
            Advanced.Refresh();
            if ((ProjectedSheet ?? _owner.ActiveSheet) is not { } sheet) return;
            bool changedSheet = _sheetId != sheet.Id;
            int oldIndex = ScopeIndex;
            _tables = sheet.Tables;
            if (changedSheet)
                _tableId = TableAt(_owner._grid?.Anchor)?.Id;
            if (_tableId is { } id && !_tables.Any(table => table.Id == id))
            {
                _tableId = null;
                forceScope = true;
            }
            string[] scopes = ["工作表区域", .. _tables.Select(table => table.Name)];
            if (!_scopes.SequenceEqual(scopes))
            {
                _scopes = scopes;
                Notify(nameof(Scopes));
                Notify(nameof(ScopeIndex));
            }
            else if (oldIndex != ScopeIndex) Notify(nameof(ScopeIndex));

            var filter = CurrentFilter(sheet);
            bool changedFilter = !WorksheetFilters.Equal(_applied, filter);
            _sheetId = sheet.Id;
            _applied = filter;
            if (IsOpen && (changedSheet || changedFilter || forceScope))
            {
                if (filter is null)
                {
                    CaptureSelection();
                }
                else
                {
                    Range = filter.Range.ToString();
                    if (changedSheet || forceScope || !TryColumn(Column, out int column) || column < filter.Range.Left || column > filter.Range.Right)
                    {
                        int preferred = _owner._grid is { } grid && grid.Anchor.Column >= filter.Range.Left && grid.Anchor.Column <= filter.Range.Right
                            ? grid.Anchor.Column : filter.Range.Left;
                        if (!filter.Columns.IsEmpty && !filter.Columns.Any(item => filter.Range.Left + item.Column == preferred))
                            preferred = filter.Range.Left + filter.Columns[0].Column;
                        Column = CellAddress.ColumnLabel(preferred);
                    }
                    if (TryColumn(Column, out column))
                        LoadColumn(column);
                }
            }
            else if (IsOpen && Mode is 2 or 4) RequestOptions();
            IsActive = IsPersonal || WorksheetFilters.HasColumnFilters(sheet);
            Summary = Describe(sheet, filter);
            UpdateCommands();
        }

        private WorkbookTable? TableAt(CellAddress? address) => address is { } cell
            ? _tables.FirstOrDefault(table => table.Range.Contains(cell)) : null;

        private WorksheetFilter? CurrentFilter(Worksheet sheet) =>
            _tableId is { } id && _tables.FirstOrDefault(table => table.Id == id) is { } table
                ? new WorksheetFilter(table.FilterRange, table.FilterColumns) : (ProjectedSheet ?? sheet).AutoFilter;

        private string Describe(Worksheet sheet, WorksheetFilter? filter)
        {
            if (filter is null) return "首行作为表头";
            var projection = ProjectedRows ?? _owner._calculation?.GetRowVisibility(sheet.Id) ?? WorksheetRowVisibility.All;
            if (!projection.IsComplete) return "筛选超出计算预算";
            int rows = filter.Range.Bottom - filter.Range.Top;
            var columns = string.Join("、", filter.Columns.OrderBy(column => column.Column).Take(8)
                .Select(column => CellAddress.ColumnLabel(filter.Range.Left + column.Column)));
            if (filter.Columns.Length > 8) columns += "…";
            int visible = projection.CountBefore(filter.Range.Bottom + 1) - projection.CountBefore(filter.Range.Top + 1);
            return filter.Columns.IsEmpty ? $"{visible:N0} / {rows:N0} 行可见" : $"{visible:N0} / {rows:N0} 行可见 · {columns} 列";
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); _owner.FocusCurrentSheet(); return; }
            if (!_owner.TryCommitPendingInput()) return;
            OpenAt(_owner._grid?.Anchor, selectColumn: false);
            FocusPicker();
        }

        internal void OpenAt(CellAddress address) => OpenAt(address, selectColumn: true);

        private void OpenAt(CellAddress? address, bool selectColumn)
        {
            if (_owner.ActiveSheet is not { } sheet) return;
            Advanced.Close();
            sheet = ProjectedSheet ?? sheet;
            PreparePanel();
            IsOpen = true;
            _tables = sheet.Tables;
            _tableId = selectColumn && address is { } cell ? _tables.FirstOrDefault(table =>
                table.ShowFilterButtons && table.FilterRange.Top == cell.Row && table.FilterRange.Contains(cell))?.Id : TableAt(address)?.Id;
            Notify(nameof(ScopeIndex));
            Refresh(forceScope: true);
            if (selectColumn && address is { } target)
            {
                Column = CellAddress.ColumnLabel(target.Column);
                LoadColumn(target.Column);
            }
        }

        private void ToggleAdvancedPanel()
        {
            if (Advanced.IsOpen) { Advanced.Close(); return; }
            if (_owner.ActiveSheet is null) return;
            if (IsPersonal)
            {
                OpenAt(_owner._grid?.Anchor, selectColumn: false);
                Status = "高级筛选会更改工作簿，请先切回工作簿视图。";
                return;
            }
            Close();
            PreparePanel();
            Advanced.Open();
        }

        private void PreparePanel()
        {
            _owner._tools.SortOpen = false;
            _owner._tools.Names.Close();
            _owner._tools.Validation.Close();
            _owner._tools.Conditions.Close();
            _owner._tools.Tables.Close();
            _owner._tools.Print.Close();
            _owner._tools.Cleanup.Close();
            _owner._tools.Charts.Close();
            _owner._tools.Sparklines.Close();
            _owner._tools.CloseAnnotations();
            _owner._tools.Audit.Close();
            _owner._tools.Outline.Close();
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
            _selectedDates.Clear();
            if (criteria is WorksheetValueFilter grouped)
                _selectedDates.UnionWith(grouped.DateGroups);
            var rank = criteria as WorksheetRankFilter;
            RankCount = (rank?.Count ?? 10).ToString(CultureInfo.CurrentCulture);
            RankDirection = rank?.Top == false ? 1 : 0;
            RankUnit = rank?.Percent == true ? 1 : 0;
            LoadAdditionalCriteria(criteria);
            int mode = criteria switch
            {
                WorksheetComparisonFilter => 1, WorksheetValueFilter { DateGroups.IsEmpty: false } => 2,
                WorksheetRankFilter => 3, WorksheetColorFilter or WorksheetIconFilter => 4, WorksheetDynamicFilter => 5, _ => 0
            };
            Values = criteria is WorksheetValueFilter values ? string.Join(Environment.NewLine, values.Values) : "";
            IncludeBlank = criteria is WorksheetValueFilter { IncludeBlank: true };
            var comparisons = (criteria as WorksheetComparisonFilter)?.Comparisons ?? [];
            First = comparisons.IsEmpty ? "" : comparisons[0].Value;
            FirstOperator = comparisons.IsEmpty ? (int)WorksheetFilterOperator.Equal : (int)comparisons[0].Operator;
            SecondEnabled = comparisons.Length > 1;
            Second = SecondEnabled ? comparisons[1].Value : "";
            SecondOperator = SecondEnabled ? (int)comparisons[1].Operator : (int)WorksheetFilterOperator.Equal;
            MatchAll = criteria is not WorksheetComparisonFilter { MatchAll: false };
            if (Mode != mode) Mode = mode;
            else if (mode is 2 or 4) RequestOptions();
        }

        private void ApplyFilter()
        {
            if (!_owner.TryCommitPendingInput()) return;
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
            if (Mode is 0 or 2)
            {
                var values = Values.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
                var dates = Mode == 2 ? _selectedDates.OrderBy(date => date.Year).ThenBy(date => date.Month).ThenBy(date => date.Day)
                    .ThenBy(date => date.Hour).ThenBy(date => date.Minute).ThenBy(date => date.Second).ToImmutableArray() : [];
                if (values.IsEmpty && dates.IsEmpty && !IncludeBlank)
                {
                    Status = Mode == 2 ? "请选择一个或多个日期分组。" : "请输入匹配值或勾选空白单元格。";
                    return;
                }
                criteria = new WorksheetValueFilter(values, IncludeBlank) { DateGroups = dates };
            }
            else if (Mode == 3)
            {
                int maximum = RankUnit == 1 ? 100 : 500;
                if (!int.TryParse(RankCount, CultureInfo.CurrentCulture, out int count) || count < 1 || count > maximum)
                {
                    Status = $"请输入 1 至 {maximum} 的整数。";
                    return;
                }
                criteria = new WorksheetRankFilter(count, Top: RankDirection == 0, Percent: RankUnit == 1);
            }
            else if (Mode == 4)
            {
                if (_selectedVisual is not { } selected)
                {
                    Status = "请选择用于筛选的颜色或图标。";
                    return;
                }
                criteria = selected;
            }
            else if (Mode == 5)
                criteria = new WorksheetDynamicFilter((WorksheetDynamicFilterKind)DynamicIndex);
            else
            {
                var first = new WorksheetFilterComparison((WorksheetFilterOperator)FirstOperator, First);
                ImmutableArray<WorksheetFilterComparison> rules = SecondEnabled
                    ? [first, new((WorksheetFilterOperator)SecondOperator, Second)] : [first];
                criteria = new WorksheetComparisonFilter(rules, MatchAll);
            }
            int column = absolute - range.Left;
            var columns = CurrentFilter(sheet) is { } existing && existing.Range == range
                ? existing.Columns.Where(item => item.Column != column) : [];
            var result = new WorksheetFilter(range, columns.Append(new WorksheetFilterColumn(column, criteria))
                .OrderBy(item => item.Column).ToImmutableArray());
            ApplyToScope(sheet, result);
        }

        private void ClearColumn()
        {
            if (!_owner.TryCommitPendingInput()) return;
            if (_owner.ActiveSheet is not { } sheet || CurrentFilter(sheet) is not { } filter || !TryColumn(Column, out int absolute)) return;
            var columns = filter.Columns.Where(item => filter.Range.Left + item.Column != absolute).ToImmutableArray();
            ApplyToScope(sheet, filter with { Columns = columns });
        }

        private void ClearFilter()
        {
            if (!_owner.TryCommitPendingInput()) return;
            if (_owner.ActiveSheet is { } sheet) ApplyToScope(sheet, null);
        }

        private void ApplyToScope(Worksheet sheet, WorksheetFilter? filter)
        {
            if (IsPersonal) { ApplyPersonal(filter); return; }
            DocumentEdit edit = _tableId is { } table
                ? new SetWorkbookTableFilter(sheet.Id, table, filter?.Columns ?? [])
                : new SetWorksheetFilter(sheet.Id, filter);
            if (_owner.Execute(edit)) Refresh();
        }

        private void ReapplyFilters()
        {
            if (!_owner.TryCommitPendingInput()) return;
            if (_owner.Session is { } session) _owner.Refresh(session.Snapshot);
        }

        private void RequestOptions()
        {
            _optionRequest.Cancel();
            if (!IsOpen || Mode is not (2 or 4)) return;
            if (Mode == 2) Set(ref _dateChoices, [], nameof(DateChoices));
            else SetVisualChoices([]);
            if (_owner._workbook is { } workbook && _owner.ActiveSheet is { } sheet &&
                TryRange(Range, out var range) && TryColumn(Column, out int column) && column >= range.Left && column <= range.Right)
            {
                if (Mode == 2) _ = LoadDatesAsync(workbook, sheet.Id, range, column, (WorksheetFilterDateLevel)DateLevel);
                else _ = LoadVisualsAsync(workbook, sheet.Id, range, column, (WorksheetFilterVisualKind)VisualTarget);
            }
            else if (Mode == 2)
                Set(ref _dateStatus, "请输入筛选区域内的列。", nameof(DateStatus));
            else
                VisualStatus = "请输入筛选区域内的列。";
        }

        private async Task LoadDatesAsync(WorkbookDocument workbook, Guid sheet, CellRange range, int column, WorksheetFilterDateLevel level)
        {
            using var request = _optionRequest.Begin();
            if (request is null) return;
            Set(ref _dateStatus, "正在读取日期…", nameof(DateStatus));
            try
            {
                var options = await Task.Run(() => new WorkbookCalculation(workbook).GetFilterDates(sheet, range, column, level,
                    cancellationToken: request.Token), request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (_owner._workbook != workbook || !IsOpen || Mode != 2) return;
                    var groups = options.Groups.Concat(_selectedDates).Distinct().ToArray();
                    Set(ref _dateChoices, groups.Select(group => new FilterDateChoice(group, _selectedDates)).ToArray(), nameof(DateChoices));
                    Set(ref _dateStatus, groups.Length == 0 ? "此列没有采用日期格式的数据。" :
                        options.IsComplete ? "" : "已列出前 1,000 个不同日期分组。", nameof(DateStatus));
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => Set(ref _dateStatus, error.Message, nameof(DateStatus))).ConfigureAwait(false);
            }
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

    private sealed class FilterDateChoice(WorksheetFilterDateGroup group, HashSet<WorksheetFilterDateGroup> selected) : Bindable
    {
        public string Label => group.Level switch
        {
            WorksheetFilterDateLevel.Year => $"{group.Year} 年",
            WorksheetFilterDateLevel.Month => $"{group.Year}.{group.Month:00}",
            WorksheetFilterDateLevel.Day => $"{group.Year}.{group.Month:00}.{group.Day:00}",
            WorksheetFilterDateLevel.Hour => $"{group.Year}.{group.Month:00}.{group.Day:00} {group.Hour:00} 时",
            WorksheetFilterDateLevel.Minute => $"{group.Year}.{group.Month:00}.{group.Day:00} {group.Hour:00}:{group.Minute:00}",
            _ => $"{group.Year}.{group.Month:00}.{group.Day:00} {group.Hour:00}:{group.Minute:00}:{group.Second:00}"
        };
        public bool IsSelected
        {
            get => selected.Contains(group);
            set
            {
                if (value ? selected.Add(group) : selected.Remove(group)) Notify(nameof(IsSelected));
            }
        }
    }
}
