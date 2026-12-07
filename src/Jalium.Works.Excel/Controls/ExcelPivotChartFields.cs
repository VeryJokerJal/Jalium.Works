using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed record PivotChartFieldButton(string Caption, string AccessibleName, WorksCommand Command, bool Filtered = false);

    private sealed class PivotChartFieldBarModel(ExcelEditor owner, Guid chartId) : Bindable
    {
        private WorkbookPivotTable? _report;
        private WorksheetPivotChartBinding? _binding;
        private ImmutableArray<PivotChartFieldButton> _fields = [];

        public ImmutableArray<PivotChartFieldButton> Fields => _fields;
        internal Guid ChartId => chartId;

        internal bool Update(WorksheetChart chart)
        {
            if (owner._workbook is not { } workbook || chart.Pivot is not { IsLinked: true, Buttons: not WorksheetPivotChartButtons.None } binding ||
                WorkbookPivotCharts.Resolve(workbook, binding) is not { } source) return false;
            if (ReferenceEquals(source.Table, _report) && _binding == binding) return !_fields.IsEmpty;
            _report = source.Table;
            _binding = binding;
            var definition = source.Table.Definition;
            var cache = WorkbookPivots.LayoutCache(definition, source.Table.Cache);
            var fields = ImmutableArray.CreateBuilder<PivotChartFieldButton>();
            Add(definition.Filters.Select(item => item.Field), WorksheetPivotChartButtons.ReportFilters, "报表筛选");
            Add(definition.RowFields, WorksheetPivotChartButtons.Categories, "分类字段");
            Add(definition.ColumnFields, WorksheetPivotChartButtons.Series, "系列字段");
            if (binding.Buttons.HasFlag(WorksheetPivotChartButtons.Values))
                for (int index = 0; index < definition.Measures.Length; index++)
                {
                    int measure = index;
                    string caption = WorkbookPivots.Caption(definition.Measures[index], cache.Fields);
                    fields.Add(new(caption, "值字段 · " + caption, new(() => owner._tools.PivotCharts.OpenLayout(chartId, measure))));
                }
            fields.Add(new("字段布局", "编辑透视图的字段布局", new(() => owner._tools.PivotCharts.OpenLayout(chartId))));
            Set(ref _fields, fields.ToImmutable(), nameof(Fields));
            return true;

            void Add(IEnumerable<int> indexes, WorksheetPivotChartButtons button, string label)
            {
                if (!binding.Buttons.HasFlag(button)) return;
                foreach (int field in indexes)
                {
                    string name = cache.Fields[field];
                    var options = definition.AxisOptions;
                    bool active = definition.Filters.Any(item => item.Field == field && !item.AllMembers) ||
                        options?.HiddenMembers.Any(item => item.Field == field) == true ||
                        options?.LabelFilters.Any(item => item.Field == field) == true ||
                        options?.DateFilters.Any(item => item.Field == field) == true ||
                        options?.ValueFilters.Any(item => item.Field == field) == true ||
                        source.Table.SlicerCriteria.Any(item => WorkbookSlicers.SameField(item.Field, name));
                    fields.Add(new(name, label + " · " + name, new(() => owner._tools.PivotCharts.Open(chartId, field)), active));
                }
            }
        }
    }

    private void RefreshPivotChartBar(WorksheetPivotChartFieldBar bar, WorksheetChart chart)
    {
        if (bar.DataContext is not PivotChartFieldBarModel model || model.ChartId != chart.Id)
            bar.DataContext = model = new(this, chart.Id);
        bar.Visibility = UiState.Visible(model.Update(chart));
        AutomationProperties.SetName(bar, "透视图字段");
    }

    private sealed class PivotChartMemberOption(FormulaValue value, bool isSelected, Action changed) : Bindable
    {
        private bool? _selected = isSelected;
        internal FormulaValue Value { get; } = value;
        public string Label => Value.Kind == FormulaValueKind.Blank ? "（空白）" : Value.Display();
        public bool? Selected
        {
            get => _selected;
            set { if (Set(ref _selected, value)) changed(); }
        }
    }

    private sealed class PivotChartTools : Bindable
    {
        private const int PageSize = 28;
        private readonly ExcelEditor _owner;
        private WorksheetChart? _chart;
        private WorkbookPivotTable? _current;
        private ImmutableArray<PivotChartMemberOption> _members = [];
        private ImmutableArray<PivotChartMemberOption> _pageMembers = [];
        private ImmutableArray<string> _reportChoices = [];
        private Guid? _chartId;
        private string _heading = "", _source = "";
        private int _field, _page, _reportChoice;
        private bool _open, _single;
        private int PageCount => Math.Max(1, (_members.Length + PageSize - 1) / PageSize);

        internal PivotChartTools(ExcelEditor owner)
        {
            _owner = owner;
            ClosePanel = new(Close);
            Apply = new(ApplySelection, () => _owner.CanEdit && _current is not null && (_single || _members.Any(item => item.Selected == true)));
            Clear = new(() => ApplyMembers([]), () => _owner.CanEdit && _current is not null);
            Layout = new(() => { if (_chartId is { } id) OpenLayout(id); });
            RefreshSource = new(() =>
            {
                if (_chart?.Pivot is { } link && _owner.TryCommitPendingInput())
                    _owner.Execute(new RefreshWorksheetPivot(link.SheetId, link.PivotId));
            }, () => _owner.CanEdit && _current is not null);
            Expand = new(() => SetDetails(true), CanShowDetails);
            Collapse = new(() => SetDetails(false), CanShowDetails);
            Previous = new(() => { _page--; PublishPage(); }, () => _page > 0);
            Next = new(() => { _page++; PublishPage(); }, () => _page + 1 < PageCount);
        }

        public WorksCommand ClosePanel { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Clear { get; }
        public WorksCommand Layout { get; }
        public WorksCommand RefreshSource { get; }
        public WorksCommand Expand { get; }
        public WorksCommand Collapse { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }

        public Visibility Visibility => UiState.Visible(_open);
        public Visibility ReportVisibility => UiState.Visible(_single);
        public Visibility AxisVisibility => UiState.Visible(!_single);
        public Visibility PageVisibility => UiState.Visible(!_single && PageCount > 1);
        public Visibility DetailsVisibility => UiState.Visible(CanShowDetails());
        public string Heading => _heading;
        public string Source => _source;
        public string PageLabel => $"{_page + 1} / {PageCount}";
        public ImmutableArray<string> ReportChoices => _reportChoices;
        public ImmutableArray<PivotChartMemberOption> PageMembers => _pageMembers;
        public int ReportChoice
        {
            get => _reportChoice;
            set { if (value >= 0 && value < _reportChoices.Length) Set(ref _reportChoice, value); }
        }

        internal void Open(Guid chartId, int field)
        {
            _chartId = chartId;
            _field = field;
            _page = 0;
            _current = null;
            _owner._tools.Charts.Close();
            _owner._tools.Pivots.Close();
            _owner._tools.Slicers.Close();
            _open = true;
            Refresh();
            Notify(nameof(Visibility));
        }

        internal void OpenLayout(Guid chartId, int measure = -1)
        {
            var chart = _owner.ActiveTab?.Charts.FirstOrDefault(item => item.Id == chartId);
            Close();
            if (chart is not null) _owner._tools.Pivots.OpenForChart(chart, measure);
        }

        internal void Close()
        {
            _chartId = null;
            _chart = null;
            _current = null;
            if (!_open) return;
            _open = false;
            Notify(nameof(Visibility));
        }

        internal void Refresh()
        {
            if (!_open) return;
            var chart = _owner.ActiveTab?.Charts.FirstOrDefault(item => item.Id == _chartId);
            if (_owner._workbook is not { } workbook || chart?.Pivot is not { IsLinked: true } link ||
                WorkbookPivotCharts.Resolve(workbook, link) is not { } source)
            {
                Close();
                return;
            }
            _chart = chart;
            if (ReferenceEquals(_current, source.Table)) return;
            try
            {
                var members = WorkbookPivotCharts.Members(source.Table, _field);
                var layout = WorkbookPivots.LayoutCache(source.Table.Definition, source.Table.Cache);
                _current = source.Table;
                _heading = layout.Fields[_field];
                _source = $"{source.Sheet.Name} · {source.Table.Definition.Name}";
                var filter = source.Table.Definition.Filters.FirstOrDefault(item => item.Field == _field);
                _single = filter is not null;
                _members = [.. members.Select(item => new PivotChartMemberOption(item.Value, item.Selected, Apply.Requery))];
                _reportChoices = _single ? ["全部项目", .. _members.Select(item => item.Label)] : [];
                _reportChoice = filter is { AllMembers: false }
                    ? Array.FindIndex(members.ToArray(), item => item.Selected) + 1 : 0;
                Notify(nameof(Heading)); Notify(nameof(Source)); Notify(nameof(ReportVisibility)); Notify(nameof(AxisVisibility));
                Notify(nameof(ReportChoices)); Notify(nameof(ReportChoice)); Notify(nameof(DetailsVisibility));
                PublishPage();
                Apply.Requery(); Clear.Requery(); RefreshSource.Requery(); Expand.Requery(); Collapse.Requery();
            }
            catch (WorksheetPivotException) { Close(); }
        }

        private void PublishPage()
        {
            _page = Math.Clamp(_page, 0, PageCount - 1);
            _pageMembers = [.. _members.Skip(_page * PageSize).Take(PageSize)];
            Notify(nameof(PageMembers)); Notify(nameof(PageLabel)); Notify(nameof(PageVisibility));
            Previous.Requery(); Next.Requery();
        }

        private void ApplySelection()
        {
            ImmutableArray<FormulaValue> selected = _single
                ? _reportChoice > 0 ? [_members[_reportChoice - 1].Value] : []
                : [.. _members.Where(item => item.Selected == true).Select(item => item.Value)];
            ApplyMembers(selected);
        }

        private void ApplyMembers(ImmutableArray<FormulaValue> selected)
        {
            if (_chart?.Pivot is not { } link || _current is not { } report || !_owner.TryCommitPendingInput()) return;
            try
            {
                var definition = WorkbookPivotCharts.SelectMembers(report, _field, selected);
                if (_owner.Execute(new SetWorksheetPivot(link.SheetId, definition)))
                    _owner.SetStatus(selected.IsEmpty ? "已清除字段筛选。" : "已更新透视图和关联报表。");
            }
            catch (WorksheetPivotException error) { _owner.SetStatus(error.Message); }
        }

        private bool CanShowDetails()
        {
            if (!_owner.CanEdit || _chart?.Pivot is not { ShowExpandCollapse: true } || _current?.Definition is not { } layout)
                return false;
            return HasChildren(layout.RowFields) || HasChildren(layout.ColumnFields);

            bool HasChildren(ImmutableArray<int> fields)
            {
                int index = fields.IndexOf(_field);
                return index >= 0 && index < fields.Length - 1;
            }
        }

        private void SetDetails(bool expanded)
        {
            if (!CanShowDetails() || _chart?.Pivot is not { } link || !_owner.TryCommitPendingInput()) return;
            _owner.Execute(new SetWorksheetPivotDetails(link.SheetId, link.PivotId, _field, null, expanded));
        }
    }
}
