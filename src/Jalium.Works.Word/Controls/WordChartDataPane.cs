using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows.Input;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Word;

public sealed record WordChartDataChange(Guid FigureId, SlideChart Chart);

/// <summary>A lookless data and design editor for a Word chart.</summary>
public sealed class WordChartDataPane : Control
{
    private readonly ChartEditorState _state;

    static WordChartDataPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordChartDataPane), new FrameworkPropertyMetadata(typeof(WordChartDataPane)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ChartEditorState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataRow))]
    public WordChartDataPane() => _state = new(this);

    public static readonly DependencyProperty FigureProperty = DependencyProperty.Register(nameof(Figure), typeof(TextFigureNode),
        typeof(WordChartDataPane), new PropertyMetadata(null, (owner, _) => ((WordChartDataPane)owner)._state.ReadFigure()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordChartDataPane), new PropertyMetadata(false, (owner, _) => ((WordChartDataPane)owner)._state.UpdateRows()));

    public TextFigureNode? Figure { get => GetValue(FigureProperty) as TextFigureNode; set => SetValue(FigureProperty, value); }
    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }
    public event EventHandler? Dismissed;
    public event EventHandler<WordChartDataChange>? ApplyRequested;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ChartDataSurface") is FrameworkElement surface) surface.DataContext = _state;
    }

    internal string Message { set => _state.Message = value; }

    internal void SetWorkbookActions(ICommand? read, ICommand? embed, ICommand? cancel, bool reading) =>
        _state.SetWorkbookActions(read, embed, cancel, reading);

    private sealed class DataRow(int index, string category, string value, Action<string> editCategory, Action<string> editValue) : Bindable
    {
        private string _category = category, _value = value;
        public int Index => index;
        public string Category
        {
            get => _category;
            set { if (Set(ref _category, value)) editCategory(value); }
        }
        public string Value
        {
            get => _value;
            set { if (Set(ref _value, value)) editValue(value); }
        }

        public override string ToString() => $"第 {index + 1} 行，{Category}，{Value}";
    }

    private sealed class ChartEditorState : Bindable
    {
        private const int PageSize = 6;
        private static readonly (WorksheetChartKind Kind, string Label)[] ChartTypes =
            [(WorksheetChartKind.Column, "柱形图"), (WorksheetChartKind.Bar, "条形图"), (WorksheetChartKind.Line, "折线图"),
             (WorksheetChartKind.Area, "面积图"), (WorksheetChartKind.Pie, "饼图"), (WorksheetChartKind.Doughnut, "环形图")];
        private readonly WordChartDataPane _owner;
        private readonly List<string> _categories = [];
        private readonly List<SeriesDraft> _series = [];
        private Guid? _figureId;
        private DataRow? _selected;
        private int _type, _index, _page, _rowsVersion;
        private string _title = "", _categoryAxis = "", _valueAxis = "", _message = "";
        private bool _legend, _labels, _sourceUnavailable, _isReadingWorkbook;
        private SlideChart? _original;
        private ICommand? _readWorkbook, _embedWorkbook, _cancelWorkbook;

        internal ChartEditorState(WordChartDataPane owner)
        {
            _owner = owner;
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            Apply = new(ApplyData, () => Editable);
            Restore = new(LoadData, () => Editable);
            AddCategory = new(AddRow, () => EditableData && _categories.Count < SlideChart.MaximumCategories);
            RemoveCategory = new(RemoveRow, () => EditableData && _categories.Count > 1 && SelectedRow is not null);
            AddSeries = new(AddColumn, () => EditableData && HasAxes && _series.Count < SlideChart.MaximumSeries);
            RemoveSeries = new(RemoveColumn, () => EditableData && _series.Count > 1);
            Previous = new(() => SetPage(_page - 1), () => _page > 0);
            Next = new(() => SetPage(_page + 1), () => (_page + 1) * PageSize < _categories.Count);
        }

        private WorksheetChartGrouping _grouping;
        public WorksheetChartGrouping Grouping
        {
            get => _grouping;
            set { if (Set(ref _grouping, value)) Notify(nameof(Preview)); }
        }
        public string[] Kinds { get; } = ChartTypes.Select(type => type.Label).ToArray();
        public DataRow[] Rows { get; private set; } = [];
        public string[] Series { get; private set; } = [];
        public WorksCommand Close { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Restore { get; }
        public WorksCommand AddCategory { get; }
        public WorksCommand RemoveCategory { get; }
        public WorksCommand AddSeries { get; }
        public WorksCommand RemoveSeries { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public SlideChart? Preview => _original is { } source && HasAxes && source.HasAxes()
            ? source with { Kind = ChartTypes[_type].Kind, Grouping = Grouping } : _original;
        public string Message { get => _message; set => Set(ref _message, value); }
        public string Summary => $"{_categories.Count} 个类别 · {_series.Count} 个系列";
        public string Pages => $"{_page + 1} / {Math.Max(1, (_categories.Count + PageSize - 1) / PageSize)}";
        public string SelectedLabel => SelectedRow is { } row ? $"编辑第 {row.Index + 1} 行" : "";
        public Visibility AxesVisibility => UiState.Visible(HasAxes);
        public Visibility SourceVisibility => UiState.Visible(_sourceUnavailable);
        public string ApplyCaption => _sourceUnavailable ? "保存内嵌副本" : "应用图表数据";
        public bool IsReadOnly => !Editable;
        public bool IsEditable => Editable;
        public bool IsDataReadOnly => !EditableData;
        public Visibility DataEditVisibility => UiState.Visible(_original?.WorkbookLink is null);
        public SlideChart? CurrentChart => _original;
        public Guid? ChartId => _figureId;
        public bool IsReadingWorkbook => _isReadingWorkbook;
        public ICommand? ReadWorkbook => _readWorkbook;
        public ICommand? EmbedWorkbook => _embedWorkbook;
        public ICommand? CancelWorkbookRead => _cancelWorkbook;
        private bool Editable => _original is not null && _owner.CanModify;
        private bool EditableData => Editable && _original?.WorkbookLink is null;
        private bool HasAxes => ChartTypes[_type].Kind is not (WorksheetChartKind.Pie or WorksheetChartKind.Doughnut);
        private SeriesDraft? Active => (uint)_index < (uint)_series.Count ? _series[_index] : null;

        public int Kind
        {
            get => _type;
            set
            {
                if ((uint)value >= (uint)ChartTypes.Length || !Set(ref _type, value)) return;
                Notify(nameof(AxesVisibility));
                Notify(nameof(Preview));
                Requery();
            }
        }
        public int ActiveSeries
        {
            get => _index;
            set
            {
                if ((uint)value >= (uint)_series.Count || !Set(ref _index, value)) return;
                Notify(nameof(SeriesName)); Notify(nameof(SeriesColor));
                UpdateRows();
            }
        }

        public string Title { get => _title; set => Set(ref _title, value); }
        public string CategoryAxis { get => _categoryAxis; set => Set(ref _categoryAxis, value); }
        public string ValueAxis { get => _valueAxis; set => Set(ref _valueAxis, value); }
        public bool Legend { get => _legend; set => Set(ref _legend, value); }
        public bool Labels { get => _labels; set => Set(ref _labels, value); }
        public DataRow? SelectedRow
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                Notify(nameof(SelectedLabel)); Notify(nameof(Category)); Notify(nameof(Value));
                RemoveCategory.Requery();
            }
        }
        public string Category
        {
            get => SelectedRow?.Category ?? "";
            set { if (EditableData && SelectedRow is { } row) row.Category = value; }
        }
        public string Value
        {
            get => SelectedRow?.Value ?? "";
            set { if (EditableData && SelectedRow is { } row) row.Value = value; }
        }
        public string SeriesName
        {
            get => Active?.Name ?? "";
            set { if (EditableData && Active is { } active) { active.Name = value; Notify(nameof(SeriesName)); } }
        }
        public string SeriesColor
        {
            get => Active?.Color ?? "";
            set { if (Active is { } active) { active.Color = value; Notify(nameof(SeriesColor)); } }
        }

        internal void SetWorkbookActions(ICommand? read, ICommand? embed, ICommand? cancel, bool reading)
        {
            Set(ref _readWorkbook, read, nameof(ReadWorkbook));
            Set(ref _embedWorkbook, embed, nameof(EmbedWorkbook));
            Set(ref _cancelWorkbook, cancel, nameof(CancelWorkbookRead));
            Set(ref _isReadingWorkbook, reading, nameof(IsReadingWorkbook));
        }

        internal void ReadFigure()
        {
            var figure = _owner.Figure;
            if (figure?.Id == _figureId && ReferenceEquals(figure?.Chart, _original) && (figure?.ChartSourceUnavailable == true) == _sourceUnavailable) return;
            _figureId = figure?.Id;
            _original = figure?.Chart;
            _sourceUnavailable = figure?.ChartSourceUnavailable == true;
            Notify(nameof(Preview)); Notify(nameof(SourceVisibility)); Notify(nameof(ApplyCaption));
            Notify(nameof(CurrentChart)); Notify(nameof(ChartId)); Notify(nameof(DataEditVisibility));
            LoadData();
        }

        internal void Requery()
        {
            Notify(nameof(IsReadOnly)); Notify(nameof(IsEditable)); Notify(nameof(IsDataReadOnly));
            Apply.Requery(); Restore.Requery(); AddCategory.Requery(); RemoveCategory.Requery(); AddSeries.Requery();
            RemoveSeries.Requery(); Previous.Requery(); Next.Requery();
        }

        private void LoadData()
        {
            _rowsVersion++;
            _categories.Clear(); _series.Clear();
            if (_original is { } chart)
            {
                _categories.AddRange(chart.Categories);
                foreach (var item in chart.Series)
                    _series.Add(new(item.Name, item.Color, item.Values.Select(value => value?.ToString("R", CultureInfo.CurrentCulture) ?? "").ToList()));
                Kind = Array.FindIndex(ChartTypes, type => type.Kind == chart.Kind);
                Grouping = chart.Grouping;
                Notify(nameof(Preview));
            }
            Title = _original?.Title ?? ""; CategoryAxis = _original?.CategoryAxisTitle ?? ""; ValueAxis = _original?.ValueAxisTitle ?? "";
            Legend = _original?.ShowLegend ?? true; Labels = _original?.ShowDataLabels == true;
            _index = _page = 0;
            Message = "";
            UpdateSeries();
        }

        private void AddRow()
        {
            _categories.Add($"类别 {_categories.Count + 1}");
            foreach (var item in _series) item.Values.Add("");
            SetPage((_categories.Count - 1) / PageSize);
            SelectedRow = Rows.LastOrDefault();
        }

        private void RemoveRow()
        {
            if (SelectedRow is not { } selected) return;
            int index = selected.Index;
            _categories.RemoveAt(index);
            foreach (var item in _series) item.Values.RemoveAt(index);
            SetPage(Math.Min(_page, (_categories.Count - 1) / PageSize));
        }

        private void SetPage(int page) { _page = page; UpdateRows(); }

        private void AddColumn()
        {
            _series.Add(new($"系列 {_series.Count + 1}", null, Enumerable.Repeat("", _categories.Count).ToList()));
            _index = _series.Count - 1;
            UpdateSeries();
        }

        private void RemoveColumn()
        {
            _series.RemoveAt(_index);
            _index = Math.Min(_index, _series.Count - 1);
            UpdateSeries();
        }

        private void UpdateSeries()
        {
            Series = _series.Select((_, index) => $"系列 {index + 1}").ToArray();
            Notify(nameof(Series)); Notify(nameof(ActiveSeries)); Notify(nameof(SeriesName)); Notify(nameof(SeriesColor));
            UpdateRows();
        }

        internal void UpdateRows()
        {
            int version = ++_rowsVersion;
            int? selected = SelectedRow?.Index;
            Rows = Active is not { } active ? [] : Enumerable.Range(_page * PageSize,
                Math.Min(PageSize, _categories.Count - _page * PageSize)).Select(index =>
                new DataRow(index, _categories[index], active.Values[index],
                    value => { if (_rowsVersion == version && (uint)index < (uint)_categories.Count) _categories[index] = value; },
                    value => { if (_rowsVersion == version && (uint)index < (uint)active.Values.Count) active.Values[index] = value; })).ToArray();
            Notify(nameof(Rows));
            SelectedRow = Rows.FirstOrDefault(row => row.Index == selected) ?? Rows.FirstOrDefault();
            Notify(nameof(Pages)); Notify(nameof(Summary));
            Requery();
        }

        private void ApplyData()
        {
            if (_figureId is not { } id) return;
            try
            {
                if (!Editable || _original is not { } original) return;
                if (!HasAxes && _series.Count != 1) throw new InvalidDataException("饼图和环形图需要单个系列。");
                var items = ImmutableArray.CreateBuilder<SlideChartSeries>(_series.Count);
                for (int seriesIndex = 0; seriesIndex < _series.Count; seriesIndex++)
                {
                    var item = _series[seriesIndex];
                    string? color = HasAxes && !string.IsNullOrWhiteSpace(item.Color) ? item.Color.Trim() : null;
                    if (original.WorkbookLink is not null)
                    {
                        items.Add(original.Series[seriesIndex] with { Color = color });
                        continue;
                    }

                    var values = ImmutableArray.CreateBuilder<double?>(_categories.Count);
                    for (int index = 0; index < item.Values.Count; index++)
                    {
                        string source = item.Values[index].Trim();
                        if (source.Length == 0) values.Add(null);
                        else if ((double.TryParse(source, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
                            double.TryParse(source, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value)) values.Add(value);
                        else throw new InvalidDataException($"{item.Name}的第 {index + 1} 个数值无效。");
                    }
                    items.Add(new(item.Name.Trim(), values.MoveToImmutable(), color));
                }
                var categories = original.WorkbookLink is null ? _categories.Select(label => label.Trim()).ToImmutableArray() : original.Categories;
                var chart = new SlideChart(ChartTypes[_type].Kind, Title.Trim(), categories,
                    items.MoveToImmutable(), Legend, Labels, HasAxes ? CategoryAxis.Trim() : "", HasAxes ? ValueAxis.Trim() : "")
                { Grouping = HasAxes ? Grouping : default, WorkbookLink = original.WorkbookLink };
                chart.Validate();
                _owner.ApplyRequested?.Invoke(_owner, new(id, chart));
            }
            catch (Exception error) { Message = error.Message; }
        }

        private sealed class SeriesDraft(string name, string? color, List<string> values)
        {
            internal string Name { get; set; } = name;
            internal string? Color { get; set; } = color;
            internal List<string> Values { get; } = values;
        }
    }
}

/// <summary>The vector chart element used inside the chart editor's default template.</summary>
public sealed class WordChartSurface : FrameworkElement
{
    public static readonly DependencyProperty ChartProperty = DependencyProperty.Register(nameof(Chart), typeof(SlideChart),
        typeof(WordChartSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty InkProperty = Paint(nameof(Ink), "#1D2C25");
    public static readonly DependencyProperty MutedProperty = Paint(nameof(Muted), "#527064");
    public static readonly DependencyProperty RuleProperty = Paint(nameof(Rule), "#DCE7DF");

    public SlideChart? Chart { get => GetValue(ChartProperty) as SlideChart; set => SetValue(ChartProperty, value); }
    public Brush Ink { get => (Brush)GetValue(InkProperty)!; set => SetValue(InkProperty, value); }
    public Brush Muted { get => (Brush)GetValue(MutedProperty)!; set => SetValue(MutedProperty, value); }
    public Brush Rule { get => (Brush)GetValue(RuleProperty)!; set => SetValue(RuleProperty, value); }

    private static DependencyProperty Paint(string name, string value) => DependencyProperty.Register(name, typeof(Brush),
        typeof(WordChartSurface), new FrameworkPropertyMetadata(UiState.Brush(value), FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext drawing)
    {
        if (Chart is not { } chart || ActualWidth <= 48 || ActualHeight <= 48) return;
        chart.Draw(new JaliumChartDrawing(drawing, color => color switch
        {
            WorksheetChartPaint.Ink => Ink, WorksheetChartPaint.Muted => Muted, WorksheetChartPaint.Rule => Rule,
            _ => UiState.Brush(SlideChart.DefaultColor((int)color - (int)WorksheetChartPaint.SeriesOne))
        }), ActualWidth, ActualHeight);
    }
}
