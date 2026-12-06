using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class PivotTools : Bindable
    {
        private enum Area { Row, Column, Value, Filter }
        private sealed record Placement(int Field, Area Area, WorkbookPivotAggregate Aggregate, FormulaValue Member, string? Caption = null);
        private static readonly string[] AreaNames = ["行", "列", "值", "筛选"];
        private static readonly string[] AggregateNames = ["求和", "计数", "平均值"];
        private readonly ExcelEditor _owner;
        private readonly List<Placement> _placements = [];
        private ImmutableArray<Guid> _sheetIds = [];
        private ImmutableArray<FormulaValue> _members = [];
        private WorkbookPivotDrilldown? _details;
        private WorkbookPivotTable? _current;
        private WorkbookPivotTable? _branchTable;
        private ImmutableArray<WorkbookPivotBranch> _branches = [];
        private WorkbookPivotBranch? _activeBranch;
        private static readonly WorkbookPivots.MemberComparer BranchMembers = new();
        private WorkbookPivotSource? _loadedSource;
        private WorkbookPivotCache? _cache;
        private Guid _sheetId, _draftId;
        private int _sourceIndex, _area, _aggregate;
        private int _field = -1, _item = -1, _layoutIndex = -1, _detailIndex = -1;
        private bool _open, _rowTotals = true, _columnTotals = true;
        private string _name = "", _sourceRange = "", _destination = "", _status = "";

        internal PivotTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => owner.ActiveSheet is not null);
            Load = new(LoadSource, () => owner.ActiveSheet is not null);
            Assign = new(AssignField, CanAssign);
            Remove = new(RemoveField, HasSelection);
            MoveUp = new(() => MoveField(-1), () => HasSelection() && Neighbor(-1) >= 0);
            MoveDown = new(() => MoveField(1), () => HasSelection() && Neighbor(1) >= 0);
            Preview = new(PreviewLayout, HasMeasures);
            Apply = new(ApplyLayout, () => owner.CanEdit && HasMeasures());
            Refresh = new(RefreshPivot, () => owner.CanEdit && _current is not null);
            Delete = new(DeletePivot, () => owner.CanEdit && _current is not null);
            Drill = new(DrillDown, () => _current is not null && owner._grid is not null);
            ToggleDetails = new(() => ChangeSelectionDetails(null), CanChangeDetails);
            ExpandField = new(() => ChangeSelectionDetails(true), CanChangeDetails);
            CollapseField = new(() => ChangeSelectionDetails(false), CanChangeDetails);
            Locate = new(LocateSource, () => _details is { } details && _detailIndex >= 0 && _detailIndex < Math.Min(30, details.Records.Length));
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Load { get; }
        public WorksCommand Assign { get; }
        public WorksCommand Remove { get; }
        public WorksCommand MoveUp { get; }
        public WorksCommand MoveDown { get; }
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
        public ObservableCollection<string> Fields { get; } = [];
        public ObservableCollection<string> Members { get; } = [];
        public ObservableCollection<string> Layout { get; } = [];
        public ObservableCollection<string> PreviewRows { get; } = [];
        public ObservableCollection<string> DetailRows { get; } = [];
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility ExistingVisibility => UiState.Visible(_current is not null);
        public Visibility HierarchyVisibility => UiState.Visible(_current is { } pivot &&
            (pivot.Definition.RowFields.Length > 1 || pivot.Definition.ColumnFields.Length > 1));
        public string BranchLabel => _current is { } pivot && _activeBranch is { } branch
            ? $"{(branch.Axis == WorkbookPivotAxis.Row ? "行" : "列")} · {pivot.Cache.Fields[branch.Member.Field]} · {Display(branch.Member.Value)}"
            : "在网格选择父级标签";
        public string BranchAction => _activeBranch is { IsExpanded: false } ? "展开分组" : "折叠分组";
        public Visibility FilterVisibility => UiState.Visible(_area == (int)Area.Filter);
        public Visibility AggregateVisibility => UiState.Visible(_area == (int)Area.Value);
        public Visibility PreviewVisibility => UiState.Visible(PreviewRows.Count > 0);
        public Visibility DetailVisibility => UiState.Visible(DetailRows.Count > 0);
        public string Name { get => _name; set => Set(ref _name, value); }
        public string SourceRange { get => _sourceRange; set => Set(ref _sourceRange, value); }
        public string Destination { get => _destination; set => Set(ref _destination, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public bool RowTotals { get => _rowTotals; set => Set(ref _rowTotals, value); }
        public bool ColumnTotals { get => _columnTotals; set => Set(ref _columnTotals, value); }
        public int SourceIndex { get => _sourceIndex; set => Set(ref _sourceIndex, value); }
        public int FieldIndex { get => _field; set { if (Set(ref _field, value)) UpdateMembers(); } }
        public int ItemIndex { get => _item; set { if (Set(ref _item, value)) Assign.Requery(); } }
        public int AggregateIndex { get => _aggregate; set { if (Set(ref _aggregate, value)) Assign.Requery(); } }
        public int AreaIndex
        {
            get => _area;
            set
            {
                if (!Set(ref _area, value)) return;
                Notify(nameof(FilterVisibility));
                Notify(nameof(AggregateVisibility));
                UpdateMembers();
            }
        }
        public int LayoutIndex { get => _layoutIndex; set { if (Set(ref _layoutIndex, value)) Requery(); } }
        public int DetailIndex { get => _detailIndex; set { if (Set(ref _detailIndex, value)) Locate.Requery(); } }

        internal void Close() => IsOpen = false;

        internal void Sync(Worksheet sheet, CellAddress address, CellRange selection)
        {
            if (!IsOpen) return;
            var pivot = sheet.PivotAt(address);
            if (_current is { } previous && pivot is { } next && !ReferenceEquals(previous, next) &&
                ReferenceEquals(previous.Cache, next.Cache) &&
                next.Definition with { CollapsedMembers = previous.Definition.CollapsedMembers } == previous.Definition)
                _current = next;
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
            Toggle.Requery(); Load.Requery(); Assign.Requery(); Remove.Requery(); MoveUp.Requery(); MoveDown.Requery();
            Preview.Requery(); Apply.Requery(); Refresh.Requery(); Delete.Requery(); Drill.Requery(); Locate.Requery();
            ToggleDetails.Requery(); ExpandField.Requery(); CollapseField.Requery();
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            _owner.CommitPendingInput();
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close(); tools.Validation.Close(); tools.Conditions.Close(); tools.Filters.Close();
            tools.Tables.Close(); tools.Print.Close(); tools.Cleanup.Close(); tools.Charts.Close();
            tools.CloseAnnotations(); tools.Audit.Close(); tools.Outline.Close(); tools.GoalSeek.Close(); tools.ArrayFormulas.Close();
            tools.Sparklines.Close();
            IsOpen = true;
            Reset(sheet, grid.Selection, sheet.PivotAt(grid.Anchor));
        }

        private void Reset(Worksheet sheet, CellRange selection, WorkbookPivotTable? pivot)
        {
            _sheetId = sheet.Id;
            _current = pivot;
            _draftId = pivot?.Definition.Id ?? Guid.NewGuid();
            _placements.Clear();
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
                _placements.AddRange(definition.RowFields.Select(field => new Placement(field, Area.Row, default, default)));
                _placements.AddRange(definition.ColumnFields.Select(field => new Placement(field, Area.Column, default, default)));
                _placements.AddRange(definition.Measures.Select(item => new Placement(item.Field, Area.Value, item.Aggregate, default, item.Caption)));
                _placements.AddRange(definition.Filters.Select(item => new Placement(item.Field, Area.Filter, default, item.Member)));
            }
            Replace(Fields, _cache?.Fields ?? []);
            FieldIndex = Fields.Count == 0 ? -1 : 0;
            UpdateMembers();
            UpdateLayout();
            Notify(nameof(ExistingVisibility));
            Notify(nameof(HierarchyVisibility));
            SyncBranch(pivot, _owner._grid?.Anchor ?? selection.Start);
            Requery();
        }

        private void LoadSource()
        {
            if (_owner._workbook is not { } workbook) return;
            _owner.CommitPendingInput();
            try
            {
                var source = ReadSourceAddress();
                var cache = _current?.Definition.Source == source ? _current.Cache : WorkbookPivots.ReadSource(_owner._workbook ?? workbook, source);
                if (_loadedSource != source || _cache is null) _placements.Clear();
                _cache = cache;
                _loadedSource = source;
                Replace(Fields, cache.Fields);
                FieldIndex = 0;
                UpdateMembers();
                UpdateLayout();
                Status = $"已读取 {cache.Fields.Length} 个字段。选择字段和区域后添加。";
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

        private void AssignField()
        {
            var area = (Area)AreaIndex;
            var aggregate = (WorkbookPivotAggregate)AggregateIndex;
            var member = area == Area.Filter ? _members[_item] : default;
            int position = _placements.FindIndex(item => item.Field == _field &&
                (area != Area.Value && item.Area != Area.Value || area == Area.Value && item.Area == Area.Value && item.Aggregate == aggregate));
            var next = new Placement(_field, area, aggregate, member);
            if (position >= 0 && _placements[position].Area == area)
                _placements[position] = next with { Caption = _placements[position].Caption };
            else
            {
                if (position >= 0) _placements.RemoveAt(position);
                position = _placements.Count;
                _placements.Add(next);
            }
            UpdateLayout(position);
            Status = "";
        }

        private void RemoveField()
        {
            if (!HasSelection()) return;
            _placements.RemoveAt(_layoutIndex);
            UpdateLayout();
        }

        private void MoveField(int direction)
        {
            int neighbor = Neighbor(direction);
            if (neighbor < 0) return;
            (_placements[neighbor], _placements[_layoutIndex]) = (_placements[_layoutIndex], _placements[neighbor]);
            UpdateLayout(neighbor);
        }

        private int Neighbor(int direction)
        {
            if (!HasSelection()) return -1;
            var area = _placements[_layoutIndex].Area;
            for (int index = _layoutIndex + direction; index >= 0 && index < _placements.Count; index += direction)
                if (_placements[index].Area == area) return index;
            return -1;
        }

        private WorkbookPivotDefinition Draft()
        {
            var source = ReadSourceAddress();
            if (source != _loadedSource || _cache is null) throw new WorksheetPivotException("请先读取此源区域的字段。");
            if (!CellAddress.TryParse(Destination, out var anchor)) throw new WorksheetPivotException("请输入当前工作表中的目标单元格。");
            var definition = new WorkbookPivotDefinition(_draftId, Name.Trim(), source, anchor,
                [.. _placements.Where(item => item.Area == Area.Row).Select(item => item.Field)],
                [.. _placements.Where(item => item.Area == Area.Column).Select(item => item.Field)],
                [.. _placements.Where(item => item.Area == Area.Value).Select(item => new WorkbookPivotMeasure(item.Field, item.Aggregate, item.Caption))])
            {
                Filters = [.. _placements.Where(item => item.Area == Area.Filter).Select(item => new WorkbookPivotFilter(item.Field, item.Member))],
                RowTotals = RowTotals, ColumnTotals = ColumnTotals,
                CollapsedMembers = _current is { } pivot && pivot.Definition.Source == source ? pivot.Definition.CollapsedMembers : []
            };
            return definition with { CollapsedMembers = WorkbookPivots.RetainCollapsedMembers(definition, _cache) };
        }

        private void PreviewLayout()
        {
            try
            {
                var result = WorkbookPivots.Preview(Draft(), _cache!, _current);
                _details = null;
                DetailRows.Clear();
                Notify(nameof(DetailVisibility));
                Replace(PreviewRows, result.Rows.Take(10).Select(row => FormatRow(row)));
                Notify(nameof(PreviewVisibility));
                Status = $"输出 {result.Range} · {result.Rows.Length} 行 · {result.Rows[0].Length} 列";
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private void ApplyLayout()
        {
            try
            {
                var definition = Draft();
                _ = WorkbookPivots.Preview(definition, _cache!, _current);
                if (!_owner.Execute(new SetWorksheetPivot(_sheetId, definition))) return;
                _owner._grid?.Select(definition.Anchor, definition.Anchor, scroll: true);
                Status = "已保存布局。选择汇总值可查看源记录。";
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private void RefreshPivot()
        {
            if (_current is not { } pivot || !_owner.Execute(new RefreshWorksheetPivot(_sheetId, pivot.Definition.Id))) return;
            if (_owner.ActiveSheet is { } sheet && _owner._grid is { } grid)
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

        private void UpdateMembers()
        {
            _members = _cache is { } cache && _field >= 0 && _field < cache.Fields.Length && _area == (int)Area.Filter
                ? WorkbookPivots.MembersFor(cache, _field) : [];
            Replace(Members, _members.Select(Display));
            ItemIndex = Members.Count == 0 ? -1 : 0;
            Assign.Requery();
        }

        private void UpdateLayout(int index = -1)
        {
            Replace(Layout, _placements.Select(item => $"{AreaNames[(int)item.Area]}  ·  {_cache!.Fields[item.Field]}" +
                (item.Area == Area.Value ? $"  ·  {AggregateNames[(int)item.Aggregate]}" :
                    item.Area == Area.Filter ? $"  ·  {Display(item.Member)}" : "")));
            LayoutIndex = index;
            PreviewRows.Clear();
            DetailRows.Clear();
            _details = null;
            Notify(nameof(PreviewVisibility));
            Notify(nameof(DetailVisibility));
            Requery();
        }

        private bool CanAssign() => _cache is { } cache && _field >= 0 && _field < cache.Fields.Length && _area is >= 0 and < 4 &&
            (_area != (int)Area.Value || _aggregate is >= 0 and < 3) && (_area != (int)Area.Filter || _item >= 0 && _item < _members.Length);
        private bool HasSelection() => _layoutIndex >= 0 && _layoutIndex < _placements.Count;
        private bool HasMeasures() => _cache is not null && _placements.Any(item => item.Area == Area.Value);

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
