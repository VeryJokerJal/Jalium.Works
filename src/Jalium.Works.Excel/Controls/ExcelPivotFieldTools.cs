using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class PivotTools
    {
        private static readonly string[] AggregateNames = ["求和", "计数", "平均值"];
        private static readonly string[] FieldAreaNames = ["行", "列", "值", "筛选"];
        private PivotFieldLayout _fieldLayout = PivotFieldLayout.Empty;
        private PivotFieldBoardItems _boardItems = PivotFieldBoardItems.Empty;
        private PivotFieldLocation? _fieldSelection;
        private WorkbookPivotCache? _boardCache, _memberCache;
        private ImmutableArray<FormulaValue> _memberValues = [];
        private ImmutableArray<string> _memberLabels = [];
        private int _destinationAreaIndex, _aggregateIndex = -1, _filterIndex = -1, _memberField = -1;
        private bool _updatingFieldOptions;

        public WorksCommand Drop { get; }
        public WorksCommand Assign { get; }
        public WorksCommand Remove { get; }
        public WorksCommand MoveUp { get; }
        public WorksCommand MoveDown { get; }
        public IReadOnlyList<string> FieldAreas => FieldAreaNames;
        public IReadOnlyList<string> Aggregates => AggregateNames;
        public ImmutableArray<string> FilterMembers => _memberLabels;
        public PivotFieldBoardItems BoardItems => _boardItems;
        public Visibility FieldBoardVisibility => UiState.Visible(_fieldCache is not null);
        public Visibility FieldOptionsVisibility => UiState.Visible(FieldSelection is not null);
        public Visibility OrderVisibility => UiState.Visible(PlacedSelection is not null);
        public Visibility AggregateVisibility => UiState.Visible(PlacedSelection?.Area == PivotFieldArea.Value);
        public bool CanChangeValueAggregate => PlacedSelection is { Area: PivotFieldArea.Value } value &&
            _fieldCache is { } cache && _fieldLayout.Values[value.Index].Field < cache.FirstCalculatedField;
        public Visibility FilterVisibility => UiState.Visible(PlacedSelection?.Area == PivotFieldArea.Filter);

        public PivotFieldLocation? FieldSelection
        {
            get => _fieldSelection;
            set
            {
                if (!Set(ref _fieldSelection, value is { } location && HasField(location) ? location : null)) return;
                if (PlacedSelection is { } placed) DestinationAreaIndex = (int)placed.Area;
                UpdateFieldOptions();
                if (PlacedSelection is { Area: PivotFieldArea.Value }) _owner.RevealPivotValueOptions();
            }
        }

        public int DestinationAreaIndex
        {
            get => _destinationAreaIndex;
            set
            {
                if ((uint)value < FieldAreaNames.Length && Set(ref _destinationAreaIndex, value)) Assign.Requery();
            }
        }

        public int AggregateIndex
        {
            get => _aggregateIndex;
            set
            {
                if (_updatingFieldOptions || !CanChangeValueAggregate || value == _aggregateIndex || (uint)value >= AggregateNames.Length ||
                    PlacedSelection is not { Area: PivotFieldArea.Value } selected || _fieldCache is not { } cache) return;
                var next = _fieldLayout.Values[selected.Index] with { Aggregate = (WorkbookPivotAggregate)value };
                string caption = WorkbookPivots.Caption(next, cache.Fields);
                if (_fieldLayout.Values.Where((_, index) => index != selected.Index)
                    .Any(item => string.Equals(WorkbookPivots.Caption(item, cache.Fields), caption, StringComparison.OrdinalIgnoreCase)))
                {
                    Status = "此汇总名称已被使用。";
                    Notify(nameof(AggregateIndex));
                    return;
                }
                _fieldLayout = _fieldLayout with { Values = _fieldLayout.Values.SetItem(selected.Index, next) };
                PublishFieldLayout(selected);
                Status = "";
            }
        }

        public int FilterIndex
        {
            get => _filterIndex;
            set
            {
                if (_updatingFieldOptions || value == _filterIndex || value < 0 || value > _memberValues.Length ||
                    PlacedSelection is not { Area: PivotFieldArea.Filter } selected) return;
                var previous = _fieldLayout.Filters[selected.Index];
                var next = new WorkbookPivotFilter(previous.Field, value == 0 ? FormulaValue.Blank : _memberValues[value - 1])
                {
                    AllMembers = value == 0
                };
                _fieldLayout = _fieldLayout with { Filters = _fieldLayout.Filters.SetItem(selected.Index, next) };
                PublishFieldLayout(selected);
                Status = "";
            }
        }

        private PivotFieldLocation? PlacedSelection =>
            FieldSelection is { Area: not PivotFieldArea.Source } selected && HasField(selected) ? selected : null;

        private PivotFieldLocation? FirstSourceField => _fieldCache is { Fields.IsEmpty: false } ? new(PivotFieldArea.Source, 0) : null;

        private bool HasField(PivotFieldLocation location) => _fieldCache is { } cache && Enum.IsDefined(location.Area) &&
            (uint)location.Index < (uint)(location.Area == PivotFieldArea.Source ? cache.Fields.Length : _fieldLayout.Count(location.Area));

        private bool CanReceiveFieldDrop(object? value) => value is PivotFieldMove { From: var from, To: var to } && HasField(from) &&
            Enum.IsDefined(to.Area) && CanPlaceIn(from, to.Area) &&
            (to.Area == PivotFieldArea.Source ? from.Area != to.Area : (uint)to.Index <= (uint)_fieldLayout.Count(to.Area));

        private void ReceiveFieldDrop(object? value)
        {
            if (value is PivotFieldMove move) MoveField(move);
        }

        private bool CanAssignField() => FieldSelection is { } selection && HasField(selection) &&
            CanPlaceIn(selection, (PivotFieldArea)DestinationAreaIndex);

        private bool CanPlaceIn(PivotFieldLocation from, PivotFieldArea area)
        {
            int field = _fieldLayout.FieldAt(from);
            if (area == PivotFieldArea.Filter && _calculatedItems.Any(item => item.Field == field)) return false;
            return area == PivotFieldArea.Value ? !_dateSlots.ContainsKey(field) :
                area == PivotFieldArea.Source || field < _fieldCache!.FirstCalculatedField;
        }

        private void AssignField()
        {
            if (FieldSelection is not { } selected) return;
            var area = (PivotFieldArea)DestinationAreaIndex;
            MoveField(new(selected, new(area, _fieldLayout.Count(area))));
        }

        private void RemoveField()
        {
            if (PlacedSelection is { } selected) MoveField(new(selected, new(PivotFieldArea.Source, 0)));
        }

        private bool CanMoveSelectedField(int direction) => PlacedSelection is { } selected &&
            (uint)(selected.Index + direction) < (uint)_fieldLayout.Count(selected.Area);

        private void MoveSelectedField(int direction)
        {
            if (PlacedSelection is not { } selected || !CanMoveSelectedField(direction)) return;
            int gap = selected.Index + (direction < 0 ? -1 : 2);
            MoveField(new(selected, new(selected.Area, gap)));
        }

        private void MoveField(PivotFieldMove move)
        {
            if (_fieldCache is not { } cache || !CanReceiveFieldDrop(move)) return;
            try
            {
                int sourceField = _fieldLayout.FieldAt(move.From);
                var next = _fieldLayout.Move(cache, move, out var selected);
                var focus = selected ?? new(PivotFieldArea.Source, sourceField);
                if (ReferenceEquals(next, _fieldLayout))
                {
                    FieldSelection = focus;
                    return;
                }
                bool removedBase = _fieldLayout.Values.Any(value => value.BaseField is { } field &&
                    !next.Rows.Contains(field) && !next.Columns.Contains(field));
                _fieldLayout = next;
                PublishFieldLayout(focus);
                Status = removedBase ? "移除基准字段后，相关值已恢复为原始汇总。" : "";
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private void PublishFieldLayout(PivotFieldLocation? selection)
        {
            RetainAxisDraft();
            if (_fieldCache is { } cache)
            {
                var source = ReferenceEquals(_boardCache, cache)
                    ? _boardItems.Source : [.. cache.Fields.Select((field, index) =>
                        new PivotFieldTile(field, index >= cache.FirstCalculatedField ? "计算字段" : null))];
                Set(ref _boardItems, new PivotFieldBoardItems(source,
                    [.. _fieldLayout.Rows.Select(field => new PivotFieldTile(cache.Fields[field], AxisTileDetail(field)))],
                    [.. _fieldLayout.Columns.Select(field => new PivotFieldTile(cache.Fields[field], AxisTileDetail(field)))],
                    [.. _fieldLayout.Values.Select(value => new PivotFieldTile(value.Caption ?? cache.Fields[value.Field],
                        ValueTileDetail(value, value.Field >= cache.FirstCalculatedField)))],
                    [.. _fieldLayout.Filters.Select(filter => new PivotFieldTile(cache.Fields[filter.Field],
                        filter.AllMembers ? "全部" : Display(filter.Member)))]), nameof(BoardItems));
            }
            else Set(ref _boardItems, PivotFieldBoardItems.Empty, nameof(BoardItems));
            _boardCache = _fieldCache;
            UpdateCalculationOwners();
            if (_fieldSelection == selection) UpdateFieldOptions();
            else FieldSelection = selection;
            ClearPivotPreview();
            Notify(nameof(FieldBoardVisibility));
            Requery();
        }

        private void UpdateFieldOptions()
        {
            _updatingFieldOptions = true;
            try
            {
                int aggregate = -1, filter = -1;
                if (PlacedSelection is { Area: PivotFieldArea.Value } value)
                    aggregate = (int)_fieldLayout.Values[value.Index].Aggregate;
                else if (PlacedSelection is { Area: PivotFieldArea.Filter } page && _fieldCache is { } cache)
                    filter = FindFilterIndex(cache, _fieldLayout.Filters[page.Index]);
                Set(ref _aggregateIndex, aggregate, nameof(AggregateIndex));
                Set(ref _filterIndex, filter, nameof(FilterIndex));
                UpdateValueOptions();
                SyncDateOptions();
                SyncAxisRules();
                Notify(nameof(FieldOptionsVisibility));
                Notify(nameof(OrderVisibility));
                Notify(nameof(AggregateVisibility));
                Notify(nameof(CanChangeValueAggregate));
                Notify(nameof(FilterVisibility));
                RequeryFieldCommands();
            }
            finally { _updatingFieldOptions = false; }
        }

        private int FindFilterIndex(WorkbookPivotCache cache, WorkbookPivotFilter filter)
        {
            bool changed = !ReferenceEquals(_memberCache, cache) || _memberField != filter.Field;
            if (changed)
            {
                _memberCache = cache;
                _memberField = filter.Field;
                _memberValues = WorkbookPivots.MembersFor(cache, filter.Field, includeMissing: true);
            }
            int index = -1;
            if (!filter.AllMembers)
            {
                for (int item = 0; item < _memberValues.Length; item++)
                    if (BranchMembers.Equals(_memberValues[item], filter.Member))
                    {
                        index = item;
                        break;
                    }
                if (index < 0)
                {
                    index = _memberValues.Length;
                    _memberValues = _memberValues.Add(filter.Member);
                    changed = true;
                }
            }
            if (changed) Set(ref _memberLabels, ["全部", .. _memberValues.Select(Display)], nameof(FilterMembers));
            return index + 1;
        }

        private void RequeryFieldCommands()
        {
            Drop.Requery(); Assign.Requery(); Remove.Requery(); MoveUp.Requery(); MoveDown.Requery(); DuplicateValue.Requery();
        }
    }
}