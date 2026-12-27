using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ChartPaneVisual(DockPanel host, WorksheetChartView view, WorksheetPivotChartFieldBar bar)
    {
        internal DockPanel Host { get; } = host;
        internal WorksheetChartView View { get; } = view;
        internal WorksheetPivotChartFieldBar Bar { get; } = bar;
        internal WorkbookCalculation? Calculation { get; set; }
    }

    private void RefreshChartOverlay()
    {
        foreach (var pane in _panes)
            if (pane.Visible) RefreshPaneObjects(pane);
    }

    private static void ClearPaneObjects(Pane pane)
    {
        pane.Overlay?.Children.Clear();
        pane.Charts.Clear();
        pane.Drawings.Clear();
        pane.Embedded.Clear();
        pane.SlicerCards.Clear();
    }

    private void RefreshPaneObjects(Pane pane)
    {
        pane.Notes?.InvalidateVisual();
        if (pane.Overlay is not { } overlay) return;
        var grid = pane.Grid;
        var viewport = grid.ContentViewport;
        overlay.Clip = new RectangleGeometry(viewport.IsEmpty ? new Rect(0, 0, 0, 0) : viewport);
        var visible = new HashSet<Guid>();
        if (ActiveSheet is { } sheet && _calculation is { } calculation && grid.SheetLayout is { } layout && !viewport.IsEmpty)
        {
            ChartPaneVisual? Position(Guid id, WorksheetChartAnchor anchor, int order, string title, string description)
            {
                var bounds = grid.ProjectSheetBounds(layout.ChartBounds(anchor));
                if (bounds.IsEmpty || bounds.Left >= viewport.Right || bounds.Right <= viewport.Left ||
                    bounds.Top >= viewport.Bottom || bounds.Bottom <= viewport.Top) return null;
                visible.Add(id);
                if (!pane.Charts.TryGetValue(id, out var entry))
                {
                    var view = new WorksheetChartView { IsHitTestVisible = false };
                    var bar = new WorksheetPivotChartFieldBar { Visibility = Visibility.Collapsed };
                    var host = new DockPanel { LastChildFill = true, ClipToBounds = true };
                    DockPanel.SetDock(bar, Dock.Top);
                    host.Children.Add(bar);
                    host.Children.Add(view);
                    entry = new(host, view, bar);
                    pane.Charts.Add(id, entry);
                    overlay.Children.Add(host);
                }
                AutomationProperties.SetName(entry.View, title.Length == 0 ? "工作表图表" : title);
                AutomationProperties.SetHelpText(entry.View, description);
                Canvas.SetLeft(entry.Host, bounds.Left);
                Canvas.SetTop(entry.Host, bounds.Top);
                entry.Host.Width = bounds.Width;
                entry.Host.Height = bounds.Height;
                entry.View.LayoutScale = grid.Zoom;
                entry.View.IsSelected = _tools.Charts.IsOpen && _tools.Charts.SelectedId == id;
                Panel.SetZIndex(entry.Host, order);
                return entry;
            }

            foreach (var chart in sheet.Charts)
            {
                if (Position(chart.Id, chart.Anchor, chart.DrawingOrder, chart.Title, chart.Formatting?.Description ?? "") is not { } entry)
                    continue;
                if (entry.Calculation != calculation || entry.View.Projection?.Chart != chart)
                {
                    entry.View.AdvancedChart = null;
                    entry.View.Projection = calculation.CalculateChart(sheet.Id, chart);
                    entry.Calculation = calculation;
                    RefreshPivotChartBar(entry.Bar, chart);
                }
            }
            foreach (var chart in WorksheetAdvancedCharts.Get(sheet))
            {
                if (Position(chart.Id, chart.Anchor, chart.DrawingOrder, chart.Title, chart.Description + " " + chart.PreviewDescription)
                    is not { } entry) continue;
                entry.Calculation = null;
                entry.View.Projection = null;
                entry.View.AdvancedChart = chart;
                entry.Bar.Visibility = Visibility.Collapsed;
            }
            RefreshWorksheetDrawingViews(pane, overlay, layout, sheet, viewport);
            RefreshEmbeddedViews(pane, overlay, layout, sheet, viewport);
        }
        else
        {
            RemoveDrawingViews(pane, overlay, []);
            RemoveEmbeddedViews(pane, overlay, []);
        }
        RefreshSlicerCards(pane, overlay, ActiveSheet, grid.SheetLayout, viewport);
        foreach (var id in pane.Charts.Keys.Where(id => !visible.Contains(id)).ToArray())
        {
            overlay.Children.Remove(pane.Charts[id].Host);
            pane.Charts.Remove(id);
        }
    }

    private sealed partial class ChartTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private WorksheetChart? _loaded;
        private Guid? _id;
        private ImmutableArray<WorksheetChartSeries> _draft = [];
        private ImmutableArray<string> _items = ["新建图表"];
        private ImmutableArray<string> _seriesNames = [];
        private bool _open, _header = true, _categories = true, _legend, _hidden, _dates, _zeros, _print;
        private int _kind, _series, _anchorKind;
        private WorksheetPivotChartButtons _pivotButtons;
        private string _title = "", _range = "", _anchor = "", _end = "", _x = "", _y = "",
            _label = "", _values = "", _labels = "", _status = "", _summary = "";
        private string _originalEnd = "", _originalX = "", _originalY = "";

        internal ChartTools(ExcelEditor owner)
        {
            _owner = owner;
            PickAdvanced = new(value =>
            {
                if (value is string option && int.TryParse(option, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                    AdvancedType = index;
            });
            SwitchAdvanced = new(SwitchSnapshot);
            ToggleAdvancedOption = new(ToggleSnapshotOption);
            OpenAdvanced = new(ToggleAdvanced, () => owner.ActiveSheet is not null);
            OpenStandard = new(BackToStandard);
            CloseAdvanced = new(DismissAdvanced);
            ApplyAdvanced = new(ApplySnapshot, () => AdvancedOpen && CanWrite && AdvancedPreview is not null);
            RemoveAdvanced = new(DeleteSnapshot, () => AdvancedOpen && CanWrite && _advancedId is not null);
            LocateAdvanced = new(LocateSnapshot, () => AdvancedOpen && _advancedId is not null);
            UseAdvancedSelection = new(() => { if (_owner.RequireSingleArea()) { LoadRange(); RefreshSnapshot(); } },
                () => owner.ActiveSheet is not null && owner._grid is not null);
            Toggle = new(TogglePanel, () => owner.ActiveSheet is not null || owner.ActiveTab is { Charts.IsEmpty: false });
            CreatePivot = new(InsertPivotChart, () => CanWrite && owner._grid is { } grid && owner.ActiveSheet?.PivotAt(grid.Anchor) is not null);
            UseSelection = new(LoadRange, () => owner.ActiveSheet is not null && owner._grid is not null);
            Apply = new(ApplyChart, () => CanWrite);
            Delete = new(DeleteChart, () => CanWrite && _loaded is not null && owner.ActiveSheet is not null);
            GoTo = new(GoToChart, () => _loaded is not null && owner.ActiveSheet is not null && owner._grid is not null);
            GoToData = new(GoToSeriesData, () => DataSource() is not null);
            Copy = new(CopyChart, () => CanCopyChart);
            ToggleFormatting = new(() => FormattingOpen = !FormattingOpen);
            UsePalette = new(ApplyPalette, _ => CanWrite && !IsPie && _loaded?.Pivot is null);
            OpenTemplate = new(() => ChooseTemplate(false), () => CanWrite && _loaded?.Pivot is null);
            SaveTemplate = new(() => ChooseTemplate(true), () => _loaded?.Pivot is null);
            NewChartSheet = new(PromoteChart, () => CanWrite && owner.CanEditStructure && owner.ActiveSheet is not null &&
                owner._workbook?.Sheets.Length < WorksheetManagement.MaximumSheets);
            EmbedChart = new(EmbedSelectedChart, () => CanWrite && owner.CanEditStructure && _loaded is not null &&
                owner.ActiveTab is { IsChartSheet: true } && _embedIndex < _embedTargets.Length && _embedTargets[_embedIndex].Protection is null);
            PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(Range) && AdvancedOpen) RefreshSnapshot();
                if (change.PropertyName is nameof(Kind) or nameof(Title) or nameof(Range) or nameof(Header) or nameof(Categories)
                    or nameof(BubbleScale) or nameof(BubbleMeasure) or nameof(ShowNegative) or nameof(RadarStyle)
                    or nameof(SeriesIndex) or nameof(SeriesName) or nameof(Values) or nameof(CategoryValues) or nameof(SizeValues)
                    or nameof(Hidden) or nameof(Dates) or nameof(Zeros) or nameof(Legend) or nameof(FormattingOpen)
                    or nameof(ShowTable) or nameof(TableKeys) or nameof(TableHorizontal) or nameof(TableVertical) or nameof(TableOutline)
                    or nameof(AxisTitle) or nameof(AxisMinimum) or nameof(AxisMaximum) or nameof(MajorUnit) or nameof(MinorUnit)
                    or nameof(LogBase) or nameof(AxisFormat) or nameof(ReverseAxis) or nameof(MajorGrid) or nameof(MinorGrid)
                    or nameof(ShowTicks) or nameof(LinkAxis) or nameof(LabelCategories) or nameof(LabelPercent) or nameof(LabelSize)
                    or nameof(LabelValues) or nameof(LabelFormat) or nameof(LinkLabels) or nameof(LegendPosition) or nameof(SeriesColor)
                    or nameof(Trend) or nameof(ErrorKind) or nameof(ErrorDirection) or nameof(ErrorAmount) or nameof(ErrorCaps)
                    or nameof(Description))
                    QueuePreview();
            };
        }

        public WorksCommand Toggle { get; }
        public WorksCommand CreatePivot { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Delete { get; }
        public WorksCommand GoTo { get; }
        public WorksCommand GoToData { get; }
        public WorksCommand Copy { get; }
        public bool IsOpen
        {
            get => _open;
            private set
            {
                if (!Set(ref _open, value)) return;
                Notify(nameof(Visibility));
                Notify(nameof(AdvancedVisibility));
                if (value) { _owner._tools.Embedded.Close(); QueuePreview(); }
                else SetPreview(null, "");
                _owner.RefreshChartOverlay();
            }
        }
        internal Guid? SelectedId => AdvancedOpen ? _advancedId : _id;
        public Visibility Visibility => UiState.Visible(IsOpen && !_advanced);
        public Visibility NewVisibility => UiState.Visible(_loaded is null);
        public Visibility DataSourceVisibility => UiState.Visible(DataSource() is not null);
        public Visibility EditVisibility => UiState.Visible(_loaded is not null);
        public Visibility SeriesSourceVisibility => UiState.Visible(_loaded is not null && _loaded.Pivot is not { IsLinked: true });
        public Visibility PivotOptionsVisibility => UiState.Visible(_loaded?.Pivot is { IsLinked: true });
        public bool PivotReportButtons
        {
            get => _pivotButtons.HasFlag(WorksheetPivotChartButtons.ReportFilters);
            set => SetPivotButtons(value, WorksheetPivotChartButtons.ReportFilters, nameof(PivotReportButtons));
        }
        public bool PivotCategoryButtons
        {
            get => _pivotButtons.HasFlag(WorksheetPivotChartButtons.Categories);
            set => SetPivotButtons(value, WorksheetPivotChartButtons.Categories, nameof(PivotCategoryButtons));
        }
        public bool PivotSeriesButtons
        {
            get => _pivotButtons.HasFlag(WorksheetPivotChartButtons.Series);
            set => SetPivotButtons(value, WorksheetPivotChartButtons.Series, nameof(PivotSeriesButtons));
        }
        public bool PivotValueButtons
        {
            get => _pivotButtons.HasFlag(WorksheetPivotChartButtons.Values);
            set => SetPivotButtons(value, WorksheetPivotChartButtons.Values, nameof(PivotValueButtons));
        }
        private void SetPivotButtons(bool value, WorksheetPivotChartButtons flag, string property)
        {
            var buttons = value ? _pivotButtons | flag : _pivotButtons & ~flag;
            Set(ref _pivotButtons, buttons, property);
        }
        public bool CanWrite => _owner.CanEdit && !_owner.HasSheetGroup && _owner.ActiveTab is { Protection: null } sheet &&
            (sheet.IsChartSheet ? _loaded is not null && sheet.ChartSheetProtection is not ({ Content: true } or { Objects: true }) : true);
        public string Action => _loaded is null ? "插入图表" : "应用更改";
        public string Title { get => _title; set => Set(ref _title, value); }
        public string Range { get => _range; set => Set(ref _range, value); }
        public string Anchor { get => _anchor; set => Set(ref _anchor, value); }
        public string EndAnchor { get => _end; set => Set(ref _end, value); }
        public string PositionX { get => _x; set => Set(ref _x, value); }
        public string PositionY { get => _y; set => Set(ref _y, value); }
        public bool Print { get => _print; set => Set(ref _print, value); }
        public int AnchorKind
        {
            get => _anchorKind;
            set
            {
                if (value < 0 || value > 2 || !Set(ref _anchorKind, value)) return;
                Notify(nameof(AbsoluteVisibility));
                Notify(nameof(RelativeVisibility));
                Notify(nameof(TwoCellVisibility));
            }
        }
        public Visibility AbsoluteVisibility => UiState.Visible(AnchorKind == (int)WorksheetChartAnchorKind.Absolute);
        public Visibility RelativeVisibility => UiState.Visible(AnchorKind != (int)WorksheetChartAnchorKind.Absolute);
        public Visibility TwoCellVisibility => UiState.Visible(AnchorKind == (int)WorksheetChartAnchorKind.TwoCell);
        public string SeriesName { get => _label; set => Set(ref _label, value); }
        public string Values { get => _values; set => Set(ref _values, value); }
        public string CategoryValues { get => _labels; set => Set(ref _labels, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public bool Header { get => _header; set => Set(ref _header, value); }
        public bool Categories { get => _categories; set => Set(ref _categories, value); }
        public bool Legend { get => _legend; set => Set(ref _legend, value); }
        public bool Hidden { get => _hidden; set => Set(ref _hidden, value); }
        public bool Dates { get => _dates; set { if (Set(ref _dates, value)) RefreshFormattingVisibility(); } }
        public bool Zeros { get => _zeros; set => Set(ref _zeros, value); }
        public int Kind
        {
            get => _kind;
            set
            {
                if (!Enum.IsDefined((WorksheetChartKind)value) || !Set(ref _kind, value)) return;
                RefreshFormattingVisibility();
                RefreshKindFields();
            }
        }
        public ImmutableArray<string> Items => _items;
        public ImmutableArray<string> SeriesNames => _seriesNames;
        public int ChartIndex
        {
            get => _owner.ActiveTab is { } sheet && _id is { } id
                ? Array.FindIndex(sheet.Charts.ToArray(), chart => chart.Id == id) + 1 : 0;
            set
            {
                if (_owner.ActiveTab is not { IsChartSheet: false } sheet || value < 0 || value > sheet.Charts.Length) return;
                Guid? id = value == 0 ? null : sheet.Charts[value - 1].Id;
                if (id != _id) Select(id);
            }
        }
        public int SeriesIndex
        {
            get => _series;
            set
            {
                if (value < 0 || value >= _draft.Length || value == _series) return;
                try { SaveSeries(); }
                catch (ArgumentException error) { Status = error.Message; Notify(nameof(SeriesIndex)); return; }
                Set(ref _series, value);
                if (IsCombo && _series < _combination.Length) SelectCombo(_series);
                LoadSeries();
            }
        }

        internal void Close()
        {
            _designRequests.Cancel();
            IsOpen = false;
            _advanced = false;
            _advancedCalculation = null;
            AdvancedPreview = null;
        }

        internal void ResetSheet()
        {
            _id = null;
            _advancedId = null;
            _existing = [];
            _loaded = null;
            Close();
            Refresh();
        }

        internal void Refresh()
        {
            var sheet = _owner.ActiveTab;
            var charts = sheet?.Charts ?? [];
            var items = charts.Select((chart, index) => string.IsNullOrWhiteSpace(chart.Title) ? $"图表 {index + 1}" : chart.Title)
                .Prepend("新建图表").ToImmutableArray();
            if (!_items.SequenceEqual(items))
            {
                _items = items;
                Notify(nameof(Items));
                Notify(nameof(ChartIndex));
            }
            if (sheet?.IsChartSheet == true || _id is { } id && charts.All(chart => chart.Id != id))
            {
                var next = charts.LastOrDefault()?.Id;
                if (_id != next) Select(next);
            }
            var active = charts.FirstOrDefault(chart => chart.Id == _id);
            if (active != _loaded) Load(active);
            ShowSummary(active);
            if (!ReferenceEquals(_previewCalculation, _owner._calculation)) QueuePreview();
            RefreshAdvanced();
            UpdateCommands();
        }

        internal void UpdateCommands()
        {
            Toggle.Requery();
            OpenAdvanced.Requery();
            UpdateAdvancedCommands();
            CreatePivot.Requery();
            UseSelection.Requery();
            Apply.Requery();
            Delete.Requery();
            GoTo.Requery();
            GoToData.Requery();
            Notify(nameof(DataSourceVisibility));
            Copy.Requery();
            UsePalette.Requery();
            SaveTemplate.Requery();
            OpenTemplate.Requery();
            Notify(nameof(CanWrite));
            RefreshChartSheetCommands();
        }

        private void InsertPivotChart()
        {
            if (!_owner.TryCommitPendingInput() || _owner._grid is not { } grid || _owner._workbook is not { } workbook ||
                _owner.ActiveSheet is not { } sheet || sheet.PivotAt(grid.Anchor) is not { } pivot) return;
            try
            {
                var chart = WorkbookPivotCharts.FromPivot(workbook, sheet.Id, pivot.Definition.Id);
                if (!_owner.Execute(new SetWorksheetChart(sheet.Id, chart.Id, chart))) return;
                Select(chart.Id);
                GoToChart();
                _owner.SetStatus("已插入与当前透视表联动的图表。");
            }
            catch (WorksheetPivotException error) { _owner.SetStatus(error.Message); }
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); return; }
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close();
            tools.Validation.Close();
            tools.Conditions.Close();
            tools.Filters.Close();
            tools.Tables.Close();
            tools.Print.Close();
            tools.Protection.Close();
            tools.Pivots.Close(); tools.PivotCharts.Close();
            tools.Cleanup.Close();
            tools.CloseAnnotations();
            tools.Audit.Close();
            tools.Outline.Close();
            tools.Sparklines.Close();
            Select(_id ?? _owner.ActiveTab?.Charts.LastOrDefault()?.Id);
            Refresh();
            IsOpen = true;
        }

        internal void Select(Guid? chart)
        {
            _id = chart;
            Notify(nameof(ChartIndex));
            var selected = _owner.ActiveTab?.Charts.FirstOrDefault(item => item.Id == chart);
            Load(selected);
            ShowSummary(selected);
            UpdateCommands();
            _owner.RefreshChartOverlay();
        }

        private void Load(WorksheetChart? chart)
        {
            _designRequests.Cancel();
            _newStyles = [];
            _loaded = chart;
            _draft = chart?.Series ?? [];
            _series = 0;
            ResetCombination();
            _seriesNames = _draft.Select(series => series.Name).ToImmutableArray();
            Notify(nameof(SeriesNames));
            Notify(nameof(SeriesIndex));
            Notify(nameof(NewVisibility));
            Notify(nameof(EditVisibility));
            _pivotButtons = chart?.Pivot?.Buttons ?? WorksheetPivotChartButtons.None;
            Notify(nameof(PivotReportButtons)); Notify(nameof(PivotCategoryButtons)); Notify(nameof(PivotSeriesButtons)); Notify(nameof(PivotValueButtons));
            Notify(nameof(SeriesSourceVisibility)); Notify(nameof(PivotOptionsVisibility));
            Notify(nameof(CopyVisibility));
            Notify(nameof(Action));
            Title = chart?.Title ?? "";
            Kind = (int)(chart?.Kind ?? WorksheetChartKind.Column);
            RadarStyle = (int)(chart?.RadarStyle ?? WorksheetRadarStyle.Standard);
            BubbleScale = (chart?.Bubble?.ScalePercent ?? 100).ToString(CultureInfo.InvariantCulture);
            BubbleMeasure = chart?.Bubble?.SizeIsWidth == true ? 1 : 0;
            ShowNegative = chart?.Bubble?.ShowNegative == true;
            RefreshKindFields();
            AnchorKind = (int)(chart?.Anchor.Kind ?? WorksheetChartAnchorKind.OneCell);
            LoadPlacement(chart?.Anchor);
            Legend = chart?.ShowLegend ?? true;
            Hidden = chart?.IncludeHiddenRows ?? false;
            Dates = chart?.DateAxis ?? false;
            Zeros = chart?.Blanks == WorksheetChartBlankMode.Zero;
            Print = chart?.PrintWithSheet ?? true;
            Status = "";
            LoadFormatting(chart?.Formatting);
            if (chart is null) LoadRange();
            else LoadSeries();
            QueuePreview();
        }

        private void LoadPlacement(WorksheetChartAnchor? anchor)
        {
            if (anchor is null || _owner.ActiveSheet is not { } sheet)
            {
                Anchor = EndAnchor = PositionX = PositionY = "";
                return;
            }
            var layout = new WorksheetGridLayout(sheet);
            var bounds = layout.ChartBounds(anchor);
            Anchor = (anchor.Absolute is null ? anchor.From.Cell : layout.CellAt(bounds.X, bounds.Y)).ToString();
            EndAnchor = _originalEnd = (anchor.To?.Cell ?? layout.CellAt(bounds.X + bounds.Width, bounds.Y + bounds.Height)).ToString();
            PositionX = _originalX = (bounds.X * WorksheetGridLayout.PointsPerPixel).ToString("0.###", CultureInfo.CurrentCulture);
            PositionY = _originalY = (bounds.Y * WorksheetGridLayout.PointsPerPixel).ToString("0.###", CultureInfo.CurrentCulture);
        }

        private void ShowSummary(WorksheetChart? chart)
        {
            if (chart is null || _owner.ActiveTab is not { } sheet || _owner._calculation is not { } calculation)
            {
                Summary = "";
                return;
            }
            var projection = calculation.CalculateChart(sheet.Id, chart);
            var names = projection.Series.Select(series => series.Name).ToImmutableArray();
            if (!_seriesNames.SequenceEqual(names))
            {
                _seriesNames = names;
                Notify(nameof(SeriesNames));
                Notify(nameof(SeriesIndex));
            }
            Summary = ChartSummary(projection) +
                (projection.HasWarnings
                    ? projection.Series.Any(series => series.Values.UsesCache || series.Categories?.UsesCache == true || series.BubbleSizes?.UsesCache == true)
                        ? "\n部分数据源不可用，显示已保存的缓存。" : "\n请检查系列引用和各列长度。"
                    : "");
        }

        private void LoadRange()
        {
            if (_owner._grid is { } grid) Range = grid.Selection.ToString();
        }

        private void LoadSeries()
        {
            if (_draft.IsEmpty) return;
            var value = _draft[_series];
            SeriesName = value.Name;
            Values = value.Values.Formula ?? "";
            CategoryValues = value.Categories?.Formula ?? "";
            SizeValues = value.BubbleSizes?.Formula ?? "";
            LoadSeriesFormatting(value.Formatting);
        }

        private void SaveSeries() => _draft = ReadSeries();

        private ImmutableArray<WorksheetChartSeries> ReadSeries()
        {
            if (_draft.IsEmpty) return _draft;
            var series = _draft[_series];
            if (_loaded?.Pivot is { IsLinked: true })
                return _draft.SetItem(_series, series with { Formatting = ReadSeriesFormatting() });
            string title = SeriesName.Trim();
            var values = Source(series.Values, Values) ?? new WorksheetChartSource(null);
            return _draft.SetItem(_series, series with
            {
                Name = title, Values = values, Categories = Source(series.Categories, CategoryValues),
                BubbleSizes = IsBubble ? Source(series.BubbleSizes, SizeValues, WorksheetChartDataKind.Numbers) : series.BubbleSizes,
                NameSource = title == series.Name ? series.NameSource : null,
                Formatting = ReadSeriesFormatting()
            });

            static WorksheetChartSource? Source(WorksheetChartSource? prior, string proposed, WorksheetChartDataKind fallback = WorksheetChartDataKind.Labels)
            {
                string input = proposed.Trim();
                if (input.Length == 0) return prior is { Formula: null } ? prior : null;
                if (input[0] != '=') input = "=" + input;
                if (prior?.Formula == input) return prior;
                return new WorksheetChartSource(input, prior?.Kind ?? fallback);
            }
        }

        private void ApplyChart()
        {
            if (!CanWrite || !_owner.TryCommitPendingInput() || _owner.ActiveTab is not { } sheet ||
                _owner._workbook is not { } workbook) return;
            try
            {
                var chart = ReadChart(workbook, sheet);
                if (_owner.Execute(new SetWorksheetChart(sheet.Id, chart.Id, chart)))
                {
                    Select(chart.Id);
                    Status = _loaded?.Id == chart.Id ? "图表已保存。" : "";
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                Status = error.Message;
            }
        }

        private WorksheetChart ReadChart(WorkbookDocument workbook, Worksheet sheet, bool preview = false)
        {
            var kind = (WorksheetChartKind)Kind;
            WorksheetChart chart;
            if (_loaded is not { } prior)
                chart = StyleNewSeries(WorksheetCharts.FromSelection(workbook, sheet.Id, ParsedRange(), kind, Title.Trim(), Header,
                    kind.UsesNumericX() || Categories, _owner._calculation))
                    with { ShowLegend = Legend, Blanks = Zeros ? WorksheetChartBlankMode.Zero : WorksheetChartBlankMode.Gap };
            else
            {
                if (prior.Pivot is not null && (kind.UsesNumericX() || IsCombo))
                    throw new ArgumentException("透视图需要类别轴，请选择雷达图或其他分类图表。");
                bool dateAxis = CanUseDates && Dates;
                var categoryKind = kind.UsesNumericX() || dateAxis ? WorksheetChartDataKind.Numbers : WorksheetChartDataKind.Labels;
                var series = ReadSeries().Select(item => item with
                {
                    Categories = item.Categories is { } source ? source with { Kind = categoryKind } : null,
                    BubbleSizes = IsBubble ? item.BubbleSizes : null, Combo = IsCombo ? item.Combo : null,
                    Formatting = CompatibleFormatting(item.Formatting)
                }).ToImmutableArray();
                if (kind.UsesNumericX() && series.Any(s => s.Categories is null))
                    throw new ArgumentException("请为每个系列指定 X 值引用。");
                if (IsBubble && series.Any(s => s.BubbleSizes is null))
                    throw new ArgumentException("请为每个系列指定气泡大小引用。");
                chart = prior with
                {
                    Title = Title.Trim(), Kind = kind, Series = series, ShowLegend = Legend, IncludeHiddenRows = Hidden,
                    Pivot = prior.Pivot is { } link ? link with { Buttons = _pivotButtons } : null,
                    DateAxis = dateAxis, Blanks = Zeros ? WorksheetChartBlankMode.Zero : WorksheetChartBlankMode.Gap,
                    Anchor = preview || sheet.IsChartSheet ? prior.Anchor : AcceptedPlacement(sheet, prior.Anchor), PrintWithSheet = Print
                };
            }
            if (IsCombo) chart = ApplyCombination(chart);
            chart = chart with
            {
                Grouping = kind.SupportsStacking() ? _grouping : default,
                Formatting = ReadFormatting(chart), Bubble = IsBubble ? ReadBubbleOptions() : null,
                RadarStyle = IsRadar ? (WorksheetRadarStyle)RadarStyle : default
            };
            foreach (var item in chart.Series)
            {
                if ((item.Combo?.Grouping ?? chart.Grouping) == WorksheetChartGrouping.Standard) continue;
                if (item.Formatting?.LinearTrend is not null)
                    throw new ArgumentException($"请在“格式与分析”中关闭“{item.Name}”的趋势线，再选择堆积。");
                var axis = item.Combo?.SecondaryAxis == true ? chart.Formatting?.SecondaryValueAxis : chart.Formatting?.ValueAxis;
                if (axis?.LogarithmicBase is not null)
                    throw new ArgumentException("堆积图需要线性坐标轴。请在“格式与分析”中清除对数底数。");
            }
            return chart;
        }

        private WorksheetChartAnchor AcceptedPlacement(Worksheet sheet, WorksheetChartAnchor old)
        {
            var anchor = new WorksheetGridLayout(sheet).ConvertAnchor(old, (WorksheetChartAnchorKind)AnchorKind);
            if (anchor.Absolute is { } absolute)
            {
                long x = PositionX == _originalX ? absolute.X : Emus(PositionX);
                long y = PositionY == _originalY ? absolute.Y : Emus(PositionY);
                return anchor with { Absolute = new(x, y) };
            }
            if (!CellAddress.TryParse(Anchor.Trim(), out var address)) throw new ArgumentException("请输入有效的图表起始单元格。");
            var end = anchor.To;
            if (end is { } marker)
            {
                var cell = marker.Cell;
                if (EndAnchor != _originalEnd)
                {
                    if (!CellAddress.TryParse(EndAnchor.Trim(), out cell)) throw new ArgumentException("请输入有效的图表结束单元格。");
                }
                else if (anchor.From.Cell != address)
                    cell = new(marker.Cell.Row + address.Row - anchor.From.Cell.Row, marker.Cell.Column + address.Column - anchor.From.Cell.Column);
                end = marker with { Cell = cell };
            }
            return anchor with { From = anchor.From with { Cell = address }, To = end };

            static long Emus(string text)
            {
                if (!double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value) ||
                    !double.IsFinite(value) || value is < 0 or > 750_000_000)
                    throw new ArgumentException("请输入有效的非负图表偏移（磅）。");
                return (long)Math.Round(value * 12_700);
            }
        }

        private CellRange ParsedRange()
        {
            var values = Range.Split(':', StringSplitOptions.TrimEntries);
            if (values.Length is < 1 or > 2 || !CellAddress.TryParse(values[0], out var first) || !CellAddress.TryParse(values[^1], out var last))
                throw new ArgumentException("请选择有效的数据区域，例如 A1:B6。");
            return new CellRange(first, last);
        }

        private void DeleteChart()
        {
            if (_loaded is not { } chart || _owner.ActiveSheet is not { } sheet || !_owner.Execute(new SetWorksheetChart(sheet.Id, chart.Id, null)))
                return;
            Status = "图表已删除，可撤销。";
        }

        private void CopyChart()
        {
            _owner.CommitPendingInput();
            if (_loaded is not { } chart || _owner.ActiveTab is not { } sheet ||
                _owner.Session?.Snapshot.Document is not WorkbookDocument document) return;
            try
            {
                var calculation = _owner._calculation is { } current && ReferenceEquals(current.SourceWorkbook, document)
                    ? current : new WorkbookCalculation(document);
                WorksClipboardHost.CopyChart(ExcelSdk.CopyChart(calculation, sheet.Id, chart.Id, System.Globalization.CultureInfo.CurrentCulture));
                Status = "已复制可编辑图表。";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Status = error.Message;
            }
        }

        private void GoToChart()
        {
            if (_loaded is not { } chart || _owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet) return;
            var layout = new WorksheetGridLayout(sheet, _owner._calculation?.GetRowVisibility(sheet.Id));
            var bounds = layout.ChartBounds(chart.Anchor);
            var address = layout.CellAt(bounds.X, bounds.Y);
            grid.Select(address, address, scroll: true);
        }

        private WorksheetRangeAddress? DataSource()
        {
            if (_owner._workbook is not { } book || _owner.ActiveTab is not { } sheet ||
                _loaded?.Series.FirstOrDefault()?.Values.Formula is not { } formula ||
                !WorksheetRangeAddress.TryParse(book, sheet.Id, formula, out var range) ||
                !book.Sheets.Any(item => item.Id == range.SheetId && item.IsVisible && !item.IsChartSheet)) return null;
            return range;
        }

        private void GoToSeriesData()
        {
            if (!_owner.TryCommitPendingInput() || DataSource() is not { } source) return;
            _owner.SelectSheet(source.SheetId);
            if (_owner.ActiveSheet?.Id == source.SheetId)
                _owner._grid?.Select(source.Range.Start, source.Range.End, scroll: true);
        }
    }
}
