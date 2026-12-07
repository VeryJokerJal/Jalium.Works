using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class PivotTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private ImmutableArray<Guid> _sheetIds = [];
        private WorkbookPivotDrilldown? _details;
        private WorkbookPivotTable? _current;
        private WorkbookPivotTable? _branchTable;
        private ImmutableArray<WorkbookPivotBranch> _branches = [];
        private WorkbookPivotBranch? _activeBranch;
        private static readonly WorkbookPivots.MemberComparer BranchMembers = new();
        private WorkbookPivotSource? _loadedSource;
        private WorkbookPivotCache? _cache;
        private Guid _sheetId, _draftId;
        private Guid? _chartContext;
        private int _sourceIndex, _detailIndex = -1;
        private bool _open, _rowTotals = true, _columnTotals = true;
        private string _name = "", _sourceRange = "", _destination = "", _status = "";

        internal PivotTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => IsOpen || owner.ActiveSheet is not null);
            Load = new(LoadSource, () => owner.ActiveSheet is not null);
            ReportOptions = new(() =>
            {
                ReportOptionsOpen = !ReportOptionsOpen;
                if (ReportOptionsOpen) AxisRulesOpen = CalculationOpen = false;
            });
            AxisRules = new(ToggleAxisRules, () => _ruleField >= 0);
            AxisRuleMode = new(SelectAxisRuleMode);
            SetAxisRule = new(ApplyAxisRule, CanSetRule);
            RestorePivotItems = new(RestoreAxisItems, HasHiddenItems);
            DateOptions = new(ToggleDateOptions, () => _dateField >= 0);
            GroupDates = new(() => ChangeDateGroups(clear: false), () => _dateField >= 0 && _dateUnits != 0);
            UngroupDates = new(() => ChangeDateGroups(clear: true), HasDateGroups);
            CalculationOptions = new(ToggleCalculationOptions, () => _cache is not null);
            SaveCalculation = new(() => ChangeCalculation(remove: false), CanSaveCalculation);
            DeleteCalculation = new(() => ChangeCalculation(remove: true), () => _cache is not null && EditingCalculation);
            InsertCalculationReference = new(AppendCalculationReference, CanInsertCalculationReference);
            SolveEarlier = new(() => MoveCalculation(-1), () => CanMoveCalculation(-1));
            SolveLater = new(() => MoveCalculation(1), () => CanMoveCalculation(1));
            Drop = new(ReceiveFieldDrop, CanReceiveFieldDrop);
            Assign = new(AssignField, CanAssignField);
            Remove = new(RemoveField, () => PlacedSelection is not null);
            DuplicateValue = new(DuplicateSelectedValue, CanDuplicateValue);
            MoveUp = new(() => MoveSelectedField(-1), () => CanMoveSelectedField(-1));
            MoveDown = new(() => MoveSelectedField(1), () => CanMoveSelectedField(1));
            Preview = new(PreviewLayout, HasMeasures);
            Apply = new(ApplyLayout, () => owner.CanEdit && HasMeasures());
            Refresh = new(RefreshPivot, () => owner.CanEdit && _current is not null);
            Delete = new(DeletePivot, () => owner.CanEdit && _current is not null);
            Drill = new(DrillDown, () => _chartContext is null && _current is not null && owner._grid is not null);
            ToggleDetails = new(() => ChangeSelectionDetails(null), CanChangeDetails);
            ExpandField = new(() => ChangeSelectionDetails(true), CanChangeDetails);
            CollapseField = new(() => ChangeSelectionDetails(false), CanChangeDetails);
            Locate = new(LocateSource, () => _details is { } details && _detailIndex >= 0 && _detailIndex < Math.Min(30, details.Records.Length));
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Load { get; }
        public WorksCommand Preview { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Refresh { get; }
        public WorksCommand Delete { get; }
        public WorksCommand Drill { get; }
        public WorksCommand ToggleDetails { get; }
        public WorksCommand ExpandField { get; }
        public WorksCommand CollapseField { get; }
        public WorksCommand Locate { get; }
        public ObservableCollection<string> SourceSheets { get; } = [];
        public ObservableCollection<string> PreviewRows { get; } = [];
        public ObservableCollection<string> DetailRows { get; } = [];
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility ExistingVisibility => UiState.Visible(_current is not null);
        public string PanelTitle => _chartContext is null ? "数据透视表" : "透视图字段布局";
        public Visibility HierarchyVisibility => UiState.Visible(_chartContext is null && _current is { } pivot &&
            (pivot.Definition.RowFields.Length > 1 || pivot.Definition.ColumnFields.Length > 1));
        public string BranchLabel => _current is { } pivot && _activeBranch is { } branch
            ? $"{(branch.Axis == WorkbookPivotAxis.Row ? "行" : "列")} · {BranchFieldName(pivot, branch.Member.Field)} · {Display(branch.Member.Value)}"
            : "在网格选择父级标签";
        public string BranchAction => _activeBranch is { IsExpanded: false } ? "展开分组" : "折叠分组";
        public Visibility PreviewVisibility => UiState.Visible(PreviewRows.Count > 0);
        public Visibility DetailVisibility => UiState.Visible(DetailRows.Count > 0);
        public string Name { get => _name; set => Set(ref _name, value); }
        public string SourceRange { get => _sourceRange; set => Set(ref _sourceRange, value); }
        public string Destination { get => _destination; set => Set(ref _destination, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public bool RowTotals { get => _rowTotals; set => Set(ref _rowTotals, value); }
        public bool ColumnTotals { get => _columnTotals; set => Set(ref _columnTotals, value); }
        public int SourceIndex { get => _sourceIndex; set => Set(ref _sourceIndex, value); }
        public int DetailIndex { get => _detailIndex; set { if (Set(ref _detailIndex, value)) Locate.Requery(); } }

        internal void Close()
        {
            _chartContext = null;
            IsOpen = false;
        }

        internal void OpenForChart(WorksheetChart chart, int measure)
        {
            if (!_owner.TryCommitPendingInput() || _owner._workbook is not { } workbook ||
                chart.Pivot is not { } link || WorkbookPivotCharts.Resolve(workbook, link) is not { } source) return;
            _chartContext = chart.Id;
            ShowPanel();
            Reset(source.Sheet, source.Table.Output, source.Table);
            if ((uint)measure < source.Table.Definition.Measures.Length) FieldSelection = new(PivotFieldArea.Value, measure);
        }

        internal bool SyncChartContext()
        {
            if (!IsOpen || _chartContext is not { } id) return false;
            var chart = _owner.ActiveTab?.Charts.FirstOrDefault(item => item.Id == id);
            if (_owner._workbook is not { } workbook || chart?.Pivot is not { } link ||
                WorkbookPivotCharts.Resolve(workbook, link) is not { } source)
            {
                Close();
                return true;
            }
            if (!ReferenceEquals(_current, source.Table)) Reset(source.Sheet, source.Table.Output, source.Table);
            return true;
        }

        internal void Sync(Worksheet sheet, CellAddress address, CellRange selection)
        {
            if (!IsOpen || SyncChartContext()) return;
            var pivot = sheet.PivotAt(address);
            if (_current is { } previous && pivot is { } next && !ReferenceEquals(previous, next) &&
                ReferenceEquals(previous.Cache, next.Cache) &&
                next.Definition with { CollapsedMembers = previous.Definition.CollapsedMembers } == previous.Definition)
            {
                _current = next;
                if (_dateGroups.SequenceEqual(previous.Definition.DateGroups))
                    _draftCollapsed = next.Definition.CollapsedMembers;
            }
            if (_sheetId != sheet.Id || pivot is not null && !ReferenceEquals(pivot, _current) ||
                _current is not null && !sheet.PivotTables.Any(item => item.Definition.Id == _current.Definition.Id))
            {
                Reset(sheet, selection, pivot);
                return;
            }
            SyncBranch(pivot, address);
        }

        internal bool ToggleGridBranch(CellGrid grid, CellAddress address)
        {
            if (!_owner.CanEdit || _owner.ActiveSheet is not { } sheet || sheet.PivotAt(address) is not { } pivot ||
                Branches(pivot).FirstOrDefault(item => item.Address == address) is not { } branch) return false;
            grid.Select(address, address, scroll: false);
            ChangeDetails(sheet, pivot, branch, !branch.IsExpanded, wholeField: false);
            return true;
        }

        private ImmutableArray<WorkbookPivotBranch> Branches(WorkbookPivotTable pivot)
        {
            if (ReferenceEquals(_branchTable, pivot)) return _branches;
            _branches = WorkbookPivots.Branches(pivot);
            _branchTable = pivot;
            return _branches;
        }

        private static string BranchFieldName(WorkbookPivotTable pivot, int index) =>
            WorkbookPivots.DateFieldSlots(pivot.Definition.DateGroups, pivot.Cache.Fields.Length).GetValueOrDefault(index)?.Name
            ?? pivot.Cache.Fields[index];

        private void SyncBranch(WorkbookPivotTable? pivot, CellAddress address)
        {
            _activeBranch = pivot is not null && ReferenceEquals(_current, pivot)
                ? Branches(pivot).FirstOrDefault(item => item.Address == address) : null;
            Notify(nameof(BranchLabel));
            Notify(nameof(BranchAction));
            ToggleDetails.Requery();
            ExpandField.Requery();
            CollapseField.Requery();
        }

        private bool CanChangeDetails() => _owner.CanEdit && _activeBranch is not null && _current is not null;

        private void ChangeSelectionDetails(bool? fieldExpanded)
        {
            if (_owner.ActiveSheet is not { } sheet || _current is not { } pivot || _activeBranch is not { } branch) return;
            ChangeDetails(sheet, pivot, branch, fieldExpanded ?? !branch.IsExpanded, fieldExpanded.HasValue);
        }

        private void ChangeDetails(Worksheet sheet, WorkbookPivotTable pivot, WorkbookPivotBranch branch, bool expanded, bool wholeField)
        {
            if (!_owner.TryCommitPendingInput()) return;
            var member = branch.Member;
            var edit = new SetWorksheetPivotDetails(sheet.Id, pivot.Definition.Id, member.Field, wholeField ? null : member.Value, expanded);
            if (!_owner.Execute(edit)) return;
            if (_owner.ActiveSheet?.PivotTables.FirstOrDefault(item => item.Definition.Id == pivot.Definition.Id) is { } next)
            {
                var matching = Branches(next).FirstOrDefault(item => item.Axis == branch.Axis && BranchMembers.Equals(item.Path, branch.Path));
                var selected = matching?.Address ?? next.Output.Start;
                _owner._grid?.Select(selected, selected, scroll: true);
            }
            Status = expanded ? "已展开下级分组。" : "已折叠下级分组，保留汇总值。";
            _owner.Activate();
        }

        internal void Requery()
        {
            Toggle.Requery(); Load.Requery(); RequeryFieldCommands(); RequeryDateOptions(); RequeryCalculationOptions();
            Preview.Requery(); Apply.Requery(); Refresh.Requery(); Delete.Requery(); Drill.Requery(); Locate.Requery();
            ToggleDetails.Requery(); ExpandField.Requery(); CollapseField.Requery();
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            _owner.CommitPendingInput();
            ShowPanel();
            Reset(sheet, grid.Selection, sheet.PivotAt(grid.Anchor));
        }

        private void ShowPanel()
        {
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close(); tools.Validation.Close(); tools.Conditions.Close(); tools.Filters.Close();
            tools.Tables.Close(); tools.Print.Close(); tools.Cleanup.Close(); tools.Charts.Close();
            tools.CloseAnnotations(); tools.Audit.Close(); tools.Outline.Close(); tools.GoalSeek.Close(); tools.ArrayFormulas.Close();
            tools.Sparklines.Close(); tools.PivotCharts.Close(); tools.Slicers.Close();
            IsOpen = true;
            Notify(nameof(PanelTitle));
            Toggle.Requery();
        }

        private void Reset(Worksheet sheet, CellRange selection, WorkbookPivotTable? pivot)
        {
            _sheetId = sheet.Id;
            _current = pivot;
            _draftId = pivot?.Definition.Id ?? Guid.NewGuid();
            _fieldLayout = pivot is null ? PivotFieldLayout.Empty : PivotFieldLayout.From(pivot.Definition);
            ResetReportOptions(pivot?.Definition.ReportLayout);
            Status = "";
            if (_owner._workbook is not { } workbook) return;
            _sheetIds = [.. workbook.Sheets.Select(item => item.Id)];
            Replace(SourceSheets, workbook.Sheets.Select(item => item.Name));
            if (pivot is null)
            {
                SourceIndex = _sheetIds.IndexOf(sheet.Id);
                SourceRange = selection.ToString();
                Destination = NextPosition(selection).ToString();
                Name = SuggestName(workbook);
                RowTotals = ColumnTotals = true;
                _cache = null;
                _loadedSource = null;
            }
            else
            {
                var definition = pivot.Definition;
                SourceIndex = _sheetIds.IndexOf(definition.Source.SheetId);
                SourceRange = definition.Source.Range.ToString();
                Destination = definition.Anchor.ToString();
                Name = definition.Name;
                RowTotals = definition.RowTotals;
                ColumnTotals = definition.ColumnTotals;
                _cache = pivot.Cache;
                _loadedSource = definition.Source;
            }
            ResetCalculatedFields(pivot?.Definition);
            ResetDateDraft(pivot?.Definition);
            ResetAxisDraft(pivot?.Definition);
            PublishFieldLayout(FirstSourceField);
            Notify(nameof(ExistingVisibility));
            Notify(nameof(HierarchyVisibility));
            SyncBranch(pivot, _owner._grid?.Anchor ?? selection.Start);
            Requery();
        }

        private void LoadSource()
        {
            if (_owner._workbook is not { } workbook) return;
            if (!_owner.TryCommitPendingInput()) return;
            try
            {
                var source = ReadSourceAddress();
                var cache = _current?.Definition.Source == source ? _current.Cache : WorkbookPivots.ReadSource(_owner._workbook ?? workbook, source);
                bool sameSource = _loadedSource == source && _cache is not null &&
                    cache.Fields.SequenceEqual(_cache.Fields, StringComparer.OrdinalIgnoreCase);
                if (!sameSource) _fieldLayout = PivotFieldLayout.Empty;
                _cache = cache;
                _loadedSource = source;
                if (!sameSource)
                {
                    ResetCalculatedFields(null);
                    ResetDateDraft(null);
                    ResetAxisDraft(null);
                }
                else if (_dateGroups.IsEmpty && _calculatedFields.IsEmpty && _calculatedItems.IsEmpty) _fieldCache = cache;
                PublishFieldLayout(sameSource ? FieldSelection ?? FirstSourceField : FirstSourceField);
                Status = $"已读取 {cache.Fields.Length} 个字段。";
            }
            catch (Exception error) when (error is WorksheetPivotException or InvalidDataException) { Status = error.Message; }
        }

        private WorkbookPivotSource ReadSourceAddress()
        {
            var pieces = SourceRange.Split(':', 2);
            if (SourceIndex < 0 || SourceIndex >= _sheetIds.Length || !CellAddress.TryParse(pieces[0], out var first) ||
                pieces.Length != 2 || !CellAddress.TryParse(pieces[1], out var last))
                throw new WorksheetPivotException("请选择源工作表并输入 A1:D20 形式的源区域。");
            var range = new CellRange(first, last);
            return new(_sheetIds[SourceIndex], new(new(range.Top, range.Left), new(range.Bottom, range.Right)));
        }

        private WorkbookPivotDefinition Draft()
        {
            var source = ReadSourceAddress();
            if (source != _loadedSource || _cache is null) throw new WorksheetPivotException("请先读取此源区域的字段。");
            if (!CellAddress.TryParse(Destination, out var anchor)) throw new WorksheetPivotException("请输入当前工作表中的目标单元格。");
            var definition = new WorkbookPivotDefinition(_draftId, Name.Trim(), source, anchor,
                _fieldLayout.Rows, _fieldLayout.Columns, _fieldLayout.Values)
            {
                RowTotals = RowTotals, ColumnTotals = ColumnTotals, ReportLayout = DraftReportLayout(),
                CollapsedMembers = _draftCollapsed, DateGroups = _dateGroups, AxisOptions = _axisOptions,
                CalculatedFields = _calculatedFields, CalculatedItems = _calculatedItems, MissingItemsLimit = DraftMissingItemsLimit()
            };
            return _fieldLayout.ApplyTo(definition, _fieldCache!);
        }

        private void PreviewLayout()
        {
            try
            {
                var definition = Draft();
                var preview = WorkbookPivots.PreviewState(definition, _cache!, _current);
                var result = preview.Projection;
                _details = null;
                DetailRows.Clear();
                Notify(nameof(DetailVisibility));
                Replace(PreviewRows, FormatValuePreview(preview, definition));
                Notify(nameof(PreviewVisibility));
                Status = $"输出 {result.Range} · {result.Rows.Length} 行 · {result.Rows[0].Length} 列";
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private void ApplyLayout()
        {
            if (!_owner.TryCommitPendingInput()) return;
            try
            {
                var definition = Draft();
                _ = WorkbookPivots.Preview(definition, _cache!, _current);
                if (!_owner.Execute(new SetWorksheetPivot(_sheetId, definition))) return;
                if (_chartContext is null) _owner._grid?.Select(definition.Anchor, definition.Anchor, scroll: true);
                Status = _chartContext is null ? "已应用透视表布局。选择汇总值可查看源记录。" : "已更新报表布局和透视图系列。";
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private void RefreshPivot()
        {
            if (_current is not { } pivot || !_owner.Execute(new RefreshWorksheetPivot(_sheetId, pivot.Definition.Id))) return;
            if (!SyncChartContext() && _owner.ActiveSheet is { } sheet && _owner._grid is { } grid)
                Reset(sheet, grid.Selection, sheet.PivotTables.FirstOrDefault(item => item.Definition.Id == pivot.Definition.Id));
            Status = "已从源区域刷新缓存和汇总值。";
        }

        private void DeletePivot()
        {
            if (_current is not { } pivot || !_owner.Execute(new DeleteWorksheetPivot(_sheetId, pivot.Definition.Id))) return;
            Status = "已移除透视表。";
        }

        private void DrillDown()
        {
            if (_current is not { } pivot || _owner._workbook is not { } workbook || _owner._grid is not { } grid) return;
            try
            {
                _details = WorkbookPivots.DrillDown(workbook, _sheetId, pivot.Definition.Id, grid.Anchor);
                PreviewRows.Clear();
                Notify(nameof(PreviewVisibility));
                Replace(DetailRows, _details.Records.Take(30).Select(record => $"源行 {record.Row + 1}  ·  {FormatRow(record.Values)}"));
                DetailIndex = DetailRows.Count == 0 ? -1 : 0;
                Notify(nameof(DetailVisibility));
                Status = $"匹配 {_details.Records.Length} 条缓存记录" + (_details.Records.Length > 30 ? " · 显示前 30 条" : "");
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private void LocateSource()
        {
            if (_details is not { } details || _detailIndex < 0 || _detailIndex >= details.Records.Length) return;
            var range = details.SourceRange;
            int row = details.Records[_detailIndex].Row;
            _owner.SelectSheet(details.SourceSheetId);
            _owner._grid?.Select(new(row, range.Left), new(row, range.Right), scroll: true);
            _owner.Activate();
        }

        private bool HasMeasures() => _cache is not null && !_fieldLayout.Values.IsEmpty;

        private static CellAddress NextPosition(CellRange source) => source.Right + 2 < CellAddress.ColumnCount
            ? new(source.Top, source.Right + 2) : new(Math.Min(source.Bottom + 2, CellAddress.RowCount - 1), source.Left);

        private static string SuggestName(WorkbookDocument workbook)
        {
            var names = workbook.Sheets.SelectMany(sheet => sheet.PivotTables).Select(item => item.Definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int index = 1;
            while (names.Contains($"Pivot{index}")) index++;
            return $"Pivot{index}";
        }

        private static string FormatRow(ImmutableArray<FormulaValue> row) =>
            string.Join("  ·  ", row.Take(6).Select(Display)) + (row.Length > 6 ? "  …" : "");

        private static string Display(FormulaValue value)
        {
            var text = value.Kind == FormulaValueKind.Blank ? "（空白）" : value.Display(culture: CultureInfo.CurrentCulture);
            return text.Length <= 50 ? text.ReplaceLineEndings(" ") : text[..50].ReplaceLineEndings(" ") + "…";
        }

        private static void Replace(ObservableCollection<string> target, IEnumerable<string> items)
        {
            target.Clear();
            foreach (var item in items) target.Add(item);
        }
    }
}
