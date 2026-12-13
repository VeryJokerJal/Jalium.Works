using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>A templateable editor surface for presentation charts and their backing data.</summary>
public sealed class SlideChartPane : Control
{
    private FrameworkElement? _surface;
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideChartPane), new PropertyMetadata(null));

    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    static SlideChartPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideChartPane),
        new FrameworkPropertyMetadata(typeof(SlideChartPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_ChartSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStateKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }
}

public partial class PowerPointEditor
{
    private void ToggleChartPane()
    {
        if (_tools.Charts.IsOpen)
            _tools.Charts.Close();
        else if (SelectedObject?.Chart is not null && TryCommitInput())
            OpenChartPane();
        _tools.NotifyInspectorMode();
    }

    private void OpenChartPane()
    {
        if (_tools.Transitions.IsOpen) _tools.Transitions.Toggle();
        if (_tools.Review.IsOpen) _tools.Review.Close();
        if (_tools.Comments.IsOpen) _tools.Comments.Close();
        if (_tools.Animations.IsOpen) _tools.Animations.Close();
        _tools.ReadingOrder.Close();
        _tools.Media.Close();
        _tools.RichText.Close();
        _tools.Layout.Close();
        _tools.Charts.Open();
        _tools.NotifyInspectorMode();
    }

    private sealed partial class ChartTools : Bindable
    {
        private const int RowsPerPage = 10;
        private readonly PowerPointEditor _owner;
        private readonly List<string> _categories = [];
        private readonly List<SeriesDraft> _series = [];
        private SlideChart? _source;
        private Guid? _shape;
        private int _kind, _activeSeries, _page;
        private string _title = "", _categoryAxis = "", _valueAxis = "", _message = "";
        private bool _legend, _labels, _open, _design;
        private string[] _seriesChoices = [];
        private ChartDataRow[] _rows = [];

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ChartDataRow))]
        internal ChartTools(PowerPointEditor owner)
        {
            _owner = owner;
            Dismiss = new(owner.ToggleChartPane);
            Apply = new(ApplyChanges, () => CanEdit);
            Reset = new(() => Load(_source!), () => CanEdit);
            AddSeries = new(InsertSeries, () => CanEditData && HasAxes && _series.Count < SlideChart.MaximumSeries);
            RemoveSeries = new(DeleteSeries, () => CanEditData && _series.Count > 1);
            AddRow = new(InsertCategory, () => CanEditData && _categories.Count < SlideChart.MaximumCategories);
            PreviousPage = new(() => SetPage(_page - 1), () => _page > 0);
            NextPage = new(() => SetPage(_page + 1), () => (_page + 1) * RowsPerPage < _categories.Count);
            ShowData = new(() => ShowDesignTab(false));
            ShowDesign = new(() => ShowDesignTab(true));
            ChooseWorkbookRange = new(ToggleWorkbookRange, () => CanEdit);
            LinkWorkbook = new(() => _ = ChooseWorkbookAsync(bind: true), () => CanEdit);
            RefreshWorkbook = new(() => _ = ChooseWorkbookAsync(bind: false), () => CanEdit && _source?.WorkbookLink?.CanRefresh == true);
            EmbedWorkbook = new(EmbedWorkbookCache, () => CanEdit && _source?.WorkbookLink is not null);
            CancelWorkbookRead = new(() => _workbookRead?.Cancel(), () => _workbookRead is not null);
        }

        private WorksheetChartGrouping _grouping;
        public WorksheetChartGrouping Grouping { get => _grouping; set => Set(ref _grouping, value); }
        public string[] Kinds { get; } = ["柱形图", "条形图", "折线图", "面积图", "饼图", "环形图"];
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility AxesVisibility => UiState.Visible(HasAxes);
        public Visibility ColorVisibility => UiState.Visible(HasAxes);
        public Visibility MessageVisibility => UiState.Visible(_message.Length != 0);
        public Visibility DataVisibility => UiState.Visible(!_design);
        public Visibility DesignVisibility => UiState.Visible(_design);
        public bool DataTab => !_design;
        public bool DesignTab => _design;
        public bool CanEdit => _source is not null && _owner.CanEdit && _workbookRead is null;
        public bool IsReadOnly => !CanEdit;
        public string Summary => $"{_categories.Count} 个类别 · {_series.Count} 个系列";
        public string PageLabel => $"{_page * RowsPerPage + 1}–{Math.Min((_page + 1) * RowsPerPage, _categories.Count)} / {_categories.Count}";
        public string[] SeriesChoices => _seriesChoices;
        public ChartDataRow[] Rows => _rows;
        public WorksCommand Dismiss { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Reset { get; }
        public WorksCommand AddSeries { get; }
        public WorksCommand RemoveSeries { get; }
        public WorksCommand AddRow { get; }
        public WorksCommand PreviousPage { get; }
        public WorksCommand NextPage { get; }
        public WorksCommand ShowData { get; }
        public WorksCommand ShowDesign { get; }

        private bool HasAxes => _kind is not (4 or 5);
        private SeriesDraft? Active => (uint)_activeSeries < (uint)_series.Count ? _series[_activeSeries] : null;
        public int Kind
        {
            get => _kind;
            set
            {
                if ((uint)value >= (uint)Kinds.Length || !Set(ref _kind, value)) return;
                Notify(nameof(AxesVisibility));
                Notify(nameof(ColorVisibility));
                AddSeries.Requery();
                Message = "";
            }
        }

        public int ActiveSeries
        {
            get => _activeSeries;
            set
            {
                if ((uint)value >= (uint)_series.Count || !Set(ref _activeSeries, value)) return;
                Notify(nameof(SeriesName));
                Notify(nameof(SeriesColor));
                RebuildRows();
            }
        }

        public string SeriesName
        {
            get => Active?.Name ?? "";
            set
            {
                if (Active is not { } active || active.Name == value) return;
                active.Name = value;
                Notify(nameof(SeriesName));
                Message = "";
            }
        }

        public string SeriesColor
        {
            get => Active?.Color ?? "";
            set
            {
                if (Active is not { } active || active.Color == value) return;
                active.Color = value;
                Notify(nameof(SeriesColor));
                Message = "";
            }
        }

        public string Title { get => _title; set { if (Set(ref _title, value)) Message = ""; } }
        public string CategoryAxis { get => _categoryAxis; set { if (Set(ref _categoryAxis, value)) Message = ""; } }
        public string ValueAxis { get => _valueAxis; set { if (Set(ref _valueAxis, value)) Message = ""; } }
        public bool Legend { get => _legend; set => Set(ref _legend, value); }
        public bool Labels { get => _labels; set => Set(ref _labels, value); }
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }

        internal void Open()
        {
            if (Set(ref _open, true, nameof(IsOpen))) { Notify(nameof(Visibility)); ShowDesignTab(false); }
            Refresh();
        }

        private void ShowDesignTab(bool design)
        {
            if (!Set(ref _design, design, nameof(DesignTab))) return;
            Notify(nameof(DataTab));
            Notify(nameof(DataVisibility));
            Notify(nameof(DesignVisibility));
        }

        internal void Close()
        {
            _workbookRead?.Cancel();
            ShowWorkbookRange(false);
            _shape = null;
            _source = null;
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        internal void Refresh()
        {
            if (!IsOpen) return;
            if (_owner.SelectedObject is not { Chart: { } chart } shape)
            {
                Close();
                _owner._tools.NotifyInspectorMode();
                return;
            }
            if (shape.Id != _shape || !ReferenceEquals(_source, chart))
            {
                if (_shape != shape.Id)
                {
                    _workbookRead?.Cancel();
                    ShowWorkbookRange(false);
                }
                _shape = shape.Id;
                _source = chart;
                Load(chart);
            }
            Notify(nameof(IsReadOnly));
            Notify(nameof(CanEdit));
            Requery();
        }

        private void Load(SlideChart chart)
        {
            RefreshWorkbookFields();
            _page = _activeSeries = 0;
            Kind = (int)chart.Kind;
            Grouping = chart.Grouping;
            Title = chart.Title;
            CategoryAxis = chart.CategoryAxisTitle;
            ValueAxis = chart.ValueAxisTitle;
            Legend = chart.ShowLegend;
            Labels = chart.ShowDataLabels;
            _categories.Clear();
            _categories.AddRange(chart.Categories);
            _series.Clear();
            _series.AddRange(chart.Series.Select(item => new SeriesDraft(item.Name, item.Color ?? "",
                item.Values.Select(value => value?.ToString("R", CultureInfo.CurrentCulture) ?? "").ToList())));
            Message = "";
            RebuildSeriesChoices();
            RebuildRows();
        }

        private void InsertSeries()
        {
            if (!CanEditData || !HasAxes || _series.Count >= SlideChart.MaximumSeries) return;
            _series.Add(new SeriesDraft($"系列 {_series.Count + 1}", "", Enumerable.Repeat("", _categories.Count).ToList()));
            _activeSeries = _series.Count - 1;
            RebuildSeriesChoices();
            RebuildRows();
        }

        private void DeleteSeries()
        {
            if (!CanEditData || _series.Count <= 1) return;
            _series.RemoveAt(_activeSeries);
            _activeSeries = Math.Min(_activeSeries, _series.Count - 1);
            RebuildSeriesChoices();
            RebuildRows();
        }

        private void InsertCategory()
        {
            if (!CanEditData || _categories.Count >= SlideChart.MaximumCategories) return;
            _categories.Add("");
            foreach (var series in _series) series.Values.Add("");
            SetPage((_categories.Count - 1) / RowsPerPage);
        }

        private void DeleteCategory(int row)
        {
            if (!CanEditData || _categories.Count <= 1 || (uint)row >= (uint)_categories.Count) return;
            _categories.RemoveAt(row);
            foreach (var series in _series) series.Values.RemoveAt(row);
            SetPage(Math.Min(_page, (_categories.Count - 1) / RowsPerPage));
        }

        private void SetPage(int page)
        {
            _page = Math.Clamp(page, 0, Math.Max(0, (_categories.Count - 1) / RowsPerPage));
            RebuildRows();
        }

        private void RebuildRows()
        {
            if (Active is not { } series) return;
            int start = _page * RowsPerPage;
            _rows = Enumerable.Range(start, Math.Min(RowsPerPage, _categories.Count - start)).Select(index =>
                new ChartDataRow(index, _categories[index], series.Values[index], DataReadOnly, DataEditVisibility,
                    label => { _categories[index] = label; Message = ""; },
                    value => { series.Values[index] = value; Message = ""; },
                    new WorksCommand(() => DeleteCategory(index), () => CanEditData && _categories.Count > 1))).ToArray();
            Notify(nameof(Rows));
            Notify(nameof(Summary));
            Notify(nameof(PageLabel));
            Requery();
        }

        private void RebuildSeriesChoices()
        {
            _seriesChoices = _series.Select((item, index) => string.IsNullOrWhiteSpace(item.Name) ? $"系列 {index + 1}" : item.Name).ToArray();
            Notify(nameof(SeriesChoices));
            Notify(nameof(ActiveSeries));
            Notify(nameof(SeriesName));
            Notify(nameof(SeriesColor));
            Notify(nameof(Summary));
        }

        private void Requery()
        {
            Apply.Requery();
            Reset.Requery();
            AddSeries.Requery();
            RemoveSeries.Requery();
            AddRow.Requery();
            PreviousPage.Requery();
            NextPage.Requery();
            RequeryWorkbookActions();
        }

        private void ApplyChanges()
        {
            if (!CanEdit || _owner.CurrentSlide is not { } slide || _shape is not { } id ||
                _owner.SelectedObject is not { Id: var selected, Chart: var current } || selected != id || !ReferenceEquals(_source, current))
                return;
            if (!HasAxes && _series.Count != 1)
            {
                Message = "饼图和环形图只使用一个系列。请先移除多余系列。";
                return;
            }
            var series = ImmutableArray.CreateBuilder<SlideChartSeries>(_series.Count);
            for (int i = 0; i < _series.Count; i++)
            {
                var draft = _series[i];
                var values = ImmutableArray.CreateBuilder<double?>(draft.Values.Count);
                for (int row = 0; row < draft.Values.Count; row++)
                {
                    string value = draft.Values[row];
                    if (string.IsNullOrWhiteSpace(value)) values.Add(null);
                    else if ((double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out double point) ||
                        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out point)) && double.IsFinite(point))
                        values.Add(point);
                    else
                    {
                        ActiveSeries = i;
                        SetPage(row / RowsPerPage);
                        ShowDesignTab(false);
                        Message = $"第 {row + 1} 行需要数值或留空。";
                        return;
                    }
                }
                series.Add(new SlideChartSeries(draft.Name.Trim(), values.MoveToImmutable(),
                    HasAxes && !string.IsNullOrWhiteSpace(draft.Color) ? draft.Color.Trim().ToUpperInvariant() : null));
            }
            var chart = new SlideChart((WorksheetChartKind)Kind, Title.Trim(), _categories.ToImmutableArray(), series.MoveToImmutable(),
                Legend, Labels, HasAxes ? CategoryAxis.Trim() : "", HasAxes ? ValueAxis.Trim() : "")
            { Grouping = HasAxes ? Grouping : default, WorkbookLink = _source?.WorkbookLink };
            try { chart.Validate(); }
            catch (InvalidDataException error) { Message = error.Message + " 颜色格式为 #RRGGBB。"; return; }
            if (_owner.Execute(new SetSlideChart(slide.Id, id, chart))) Message = HasWorkbookLink ? "已应用图表样式。" : "已应用图表数据。";
        }

        private sealed record SeriesDraft(string InitialName, string InitialColor, List<string> Values)
        {
            internal string Name { get; set; } = InitialName;
            internal string Color { get; set; } = InitialColor;
        }

        public sealed class ChartDataRow(int index, string label, string value, bool readOnly, Visibility editVisibility, Action<string> setLabel,
            Action<string> setValue, WorksCommand remove) : Bindable
        {
            private string _label = label, _value = value;
            public string LabelName => $"第 {index + 1} 行类别";
            public string ValueName => $"第 {index + 1} 行数值";
            public string RemoveName => $"删除第 {index + 1} 行";
            public bool IsReadOnly { get; } = readOnly;
            public Visibility EditVisibility { get; } = editVisibility;
            public WorksCommand Remove { get; } = remove;
            public string Label { get => _label; set { if (Set(ref _label, value)) setLabel(value); } }
            public string Value { get => _value; set { if (Set(ref _value, value)) setValue(value); } }
        }
    }
}
