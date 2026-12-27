using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private WordChartDataPane? _chartData;

    private bool FigurePagePoint(WordPagePoint point) => _tools.Figures.PickPage(point);

    private void BindChartData()
    {
        UnbindChartData();
        _chartData = GetTemplateChild("PART_ChartData") as WordChartDataPane;
        if (_chartData is null) return;
        _chartData.ApplyRequested += ApplyChartData;
        _chartData.Dismissed += DismissChartData;
    }

    private void UnbindChartData()
    {
        if (_chartData is null) return;
        _chartData.ApplyRequested -= ApplyChartData;
        _chartData.Dismissed -= DismissChartData;
        _tools.Figures.CancelChartWorkbookRead();
        _chartData.SetWorkbookActions(null, null, null, false);
        _chartData.Figure = null;
        _chartData = null;
    }

    private void ApplyChartData(object? sender, WordChartDataChange edit) => _tools.Figures.ApplyChart(edit);
    private void DismissChartData(object? sender, EventArgs args) => _tools.Figures.CloseData();

    private sealed record FigureRow(TextFigure Figure)
    {
        public string Name => Figure.Root.Name.Length == 0 ? Kind : Figure.Root.Name;
        public string Kind => Figure.Root.Kind switch
        {
            TextFigureKind.Ellipse => "椭圆", TextFigureKind.Connector => "连接线", TextFigureKind.TextBox => "文本框",
            TextFigureKind.WordArt => "艺术字", TextFigureKind.Group => $"组合 · {Figure.Root.Children.Length}",
            TextFigureKind.Chart => "图表", TextFigureKind.Ink => "手写墨迹", _ => "矩形"
        };
    }

    private sealed partial class FigureTools : Bindable
    {
        private readonly WordEditor _owner;
        private readonly LatestUiRequest _locating = new();
        private TextDocument? _document;
        private DocumentSnapshot? _snapshot;
        private WordFigureLayout? _layout;
        private FigureRow? _selected, _reference;
        private bool _open, _snap, _chartOpen, _updatingRows;
        private string _name = "", _x = "", _y = "", _width = "", _height = "", _rotation = "", _text = "", _status = "";
        private string? _fill;

        internal FigureTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => _owner.Session is not null);
            Insert = new(value => { if (value is string name && Enum.TryParse<TextFigureKind>(name, out var kind)) InsertFigure(kind); }, _ => CanEdit);
            Apply = new(ApplyFigure, () => CanEdit && Selected is not null);
            Delete = new(() => Execute(new RemoveTextFigure(Selected!.Figure.Root.Id)), () => CanEdit && Selected is not null);
            Group = new(GroupSelection, () => CanPair && Selected?.Figure.Root.Kind is not (TextFigureKind.Chart or TextFigureKind.Ink) &&
                Reference?.Figure.Root.Kind is not (TextFigureKind.Chart or TextFigureKind.Ink));
            Ungroup = new(() => Execute(new UngroupTextFigure(Selected!.Figure.Root.Id)), () => CanEdit && Selected?.Figure.Root.Kind == TextFigureKind.Group);
            Align = new(value =>
            {
                if (value is string name && Enum.TryParse<TextFigureAlignment>(name, out var alignment))
                    Execute(new AlignTextFigures([Reference!.Figure.Root.Id, Selected!.Figure.Root.Id], alignment));
            }, _ => CanPair);
            Layer = new(value => SetLayer(value as string), _ => CanEdit && Selected is not null);
            Palette = new(value =>
            {
                _fill = (value as string) switch { "Blue" => "#D6E5F6", "Ivory" => "#F5E6C9", "Green" => "#DAE8D8", _ => null };
                Notify(nameof(FillLabel));
            }, _ => CanEdit && Selected?.Figure.Root.Kind is not (null or TextFigureKind.Group or TextFigureKind.Connector or TextFigureKind.Chart or TextFigureKind.Ink));
            Locate = new(() => _ = LocateAsync(Selected?.Figure.Root.Id, null), () => Selected is not null);
            OpenChartData = new(() => SetDataOpen(true), () => _owner._chartData is not null && Selected?.Figure.Root.Chart is not null);
            CopyChart = new(CopySelectedChart, () => Selected?.Figure.Root.Chart is not null);
            CopyShape = new(CopySelectedShape, () => Selected?.Figure.Root is { Chart: null });
            PasteChart = new(owner.PasteChartFromClipboard, () => owner.CanPasteBody);
            ReadChartWorkbook = new(parameter => _ = ReadChartWorkbookAsync(parameter as ChartWorkbookRangeRequest), _ => CanEditChart);
            EmbedChartWorkbook = new(EmbedChartWorkbookCache, () => CanEditChart && Selected?.Figure.Root.Chart?.WorkbookLink is not null);
            StopChartWorkbook = new(CancelChartWorkbookRead, () => _chartWorkbookRead is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Insert { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Delete { get; }
        public WorksCommand Group { get; }
        public WorksCommand Ungroup { get; }
        public WorksCommand Align { get; }
        public WorksCommand Layer { get; }
        public WorksCommand Palette { get; }
        public WorksCommand Locate { get; }
        public WorksCommand OpenChartData { get; }
        public WorksCommand CopyChart { get; }
        public WorksCommand CopyShape { get; }
        public WorksCommand PasteChart { get; }
        public ImmutableArray<FigureRow> Rows { get; private set; } = [];

        private bool CanEdit => _owner.CanEdit;
        private bool CanPair => CanEdit && Selected is not null && Reference is not null && Selected != Reference;
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility SelectionVisibility => UiState.Visible(Selected is not null && !_chartOpen);
        public Visibility ChartDataVisibility => UiState.Visible(_chartOpen && Selected?.Figure.Root.Chart is not null);
        public Visibility ChartButtonVisibility => UiState.Visible(Selected?.Figure.Root.Chart is not null);
        public Visibility ShapeButtonVisibility => UiState.Visible(Selected?.Figure.Root is { Chart: null });
        public bool RotationReadOnly => !CanEdit || Selected?.Figure.Root.Chart is not null;
        public Visibility TextVisibility => UiState.Visible(Selected?.Figure.Root.Kind is TextFigureKind.Rectangle or TextFigureKind.Ellipse or TextFigureKind.TextBox or TextFigureKind.WordArt);
        public bool IsReadOnly => !CanEdit;
        public bool PositionReadOnly => IsReadOnly || Selected?.Figure.Anchor is not { HorizontalAlignment: TextPictureAlignment.Offset, VerticalAlignment: TextPictureAlignment.Offset };

        public FigureRow? Selected
        {
            get => _selected;
            set
            {
                if (_updatingRows) return;
                var previousId = _selected?.Figure.Root.Id;
                if (!Set(ref _selected, value)) return;
                if (previousId != value?.Figure.Root.Id) CancelChartWorkbookRead();
                LoadSelection();
                if (Selected?.Figure.Root.Chart is null) SetDataOpen(false);
                Notify(nameof(SelectionVisibility));
                Notify(nameof(ChartDataVisibility));
                Notify(nameof(ChartButtonVisibility));
                Notify(nameof(ShapeButtonVisibility));
                Notify(nameof(TextVisibility));
                Requery();
            }
        }

        public FigureRow? Reference { get => _reference; set { if (!_updatingRows && Set(ref _reference, value)) Requery(); } }
        public string Name { get => _name; set => Set(ref _name, value); }
        public string X { get => _x; set => Set(ref _x, value); }
        public string Y { get => _y; set => Set(ref _y, value); }
        public string Width { get => _width; set => Set(ref _width, value); }
        public string Height { get => _height; set => Set(ref _height, value); }
        public string Rotation { get => _rotation; set => Set(ref _rotation, value); }
        public string Text { get => _text; set => Set(ref _text, value); }
        public string Status { get => _status; set => Set(ref _status, value); }
        public bool Snap { get => _snap; set => Set(ref _snap, value); }
        public string FillLabel => _fill ?? "无填充";

        internal void Refresh(DocumentSnapshot snapshot)
        {
            if (_snapshot == snapshot || snapshot.Document is not TextDocument document) return;
            _snapshot = snapshot;
            _layout = null;
            _locating.Cancel();
            var previous = _document;
            _document = document;
            if (!IsOpen || previous?.Figures == document.Figures) return;
            RefreshRows();
        }

        internal void Reset()
        {
            Close();
            _document = null;
            _snapshot = null;
            _layout = null;
            Rows = [];
            Selected = Reference = null;
            Notify(nameof(Rows));
        }

        internal void Dispose()
        {
            Reset();
            _locating.Dispose();
        }

        internal void Close()
        {
            SetDataOpen(false);
            IsOpen = false;
            _locating.Cancel();
            Status = "";
        }

        internal void Requery()
        {
            Notify(nameof(IsReadOnly)); Notify(nameof(PositionReadOnly)); Notify(nameof(RotationReadOnly));
            Toggle.Requery(); Insert.Requery(); Apply.Requery(); Delete.Requery(); Group.Requery(); Ungroup.Requery();
            Align.Requery(); Layer.Requery(); Palette.Requery(); Locate.Requery(); OpenChartData.Requery();
            CopyChart.Requery(); PasteChart.Requery(); CopyShape.Requery();
            UpdateChartPane();
        }

        internal void ApplyChart(WordChartDataChange change)
        {
            if (!CanEditChart || _owner._chartData is not { } pane || Selected?.Figure.Root.Id != change.FigureId) return;
            Execute(new SetTextChart(change.FigureId, change.Chart), change.FigureId);
            pane.Message = Status.Length == 0 ? "图表已更新。" : Status;
        }

        internal void CloseData() => SetDataOpen(false);

        private void SetDataOpen(bool open)
        {
            _chartOpen = open;
            if (!open) CancelChartWorkbookRead();
            Notify(nameof(ChartDataVisibility)); Notify(nameof(SelectionVisibility));
            UpdateChartPane();
        }

        private void UpdateChartPane()
        {
            ReadChartWorkbook.Requery(); EmbedChartWorkbook.Requery(); StopChartWorkbook.Requery();
            if (_owner._chartData is not { } pane) return;
            pane.Figure = _chartOpen ? Selected?.Figure.Root : null;
            pane.CanModify = CanEditChart;
            pane.SetWorkbookActions(ReadChartWorkbook, EmbedChartWorkbook, StopChartWorkbook, _chartWorkbookRead is not null);
        }

        internal bool Reveal(Guid figureId)
        {
            if (!IsOpen) TogglePane();
            if (!IsOpen || Rows.FirstOrDefault(row => row.Figure.Root.Id == figureId) is not { } row) return false;
            Selected = row;
            if (row.Figure.Root.Chart is not null) SetDataOpen(true);
            _ = LocateAsync(figureId, null);
            return true;
        }

        internal bool PickPage(WordPagePoint point)
        {
            if (!IsOpen || _document is not { Figures.IsEmpty: false }) return false;
            _ = LocateAsync(null, point);
            return true;
        }

        private void TogglePane()
        {
            if (IsOpen) { Close(); return; }
            if (_owner.Session?.Snapshot is not { Document: TextDocument } snapshot || !_owner._tools.PageBands.Close() || !_owner._tools.Pictures.Close()) return;
            _owner.CloseComments(); _owner.CloseProofing(); _owner.CloseRevisions(); _owner.CloseDecorations(); _owner.CloseNotes(); _owner.CloseReferences();
            _owner._tools.TablesVisible = false;
            _owner._tools.Navigation.Close();
            _owner._tools.Sections.Close();
            IsOpen = true;
            Refresh(snapshot);
            RefreshRows();
        }

        private void RefreshRows(Guid? preferred = null)
        {
            var selectedId = preferred ?? Selected?.Figure.Root.Id;
            var referenceId = Reference?.Figure.Root.Id;
            Rows = _document?.Figures.Select(figure => new FigureRow(figure)).ToImmutableArray() ?? [];
            // Replacing the ListBox items can temporarily clear its two-way selection.
            _updatingRows = true;
            try { Notify(nameof(Rows)); }
            finally { _updatingRows = false; }
            var selected = Rows.FirstOrDefault(item => item.Figure.Root.Id == selectedId) ?? Rows.FirstOrDefault();
            if (Equals(Selected, selected)) Notify(nameof(Selected));
            else Selected = selected;
            var reference = Rows.FirstOrDefault(item => item != Selected && item.Figure.Root.Id == referenceId) ?? Rows.FirstOrDefault(item => item != Selected);
            if (Equals(Reference, reference)) Notify(nameof(Reference));
            else Reference = reference;
        }

        private void LoadSelection()
        {
            var figure = Selected?.Figure;
            var node = figure?.Root;
            Name = node?.Name ?? "";
            X = Number(figure?.Anchor.X); Y = Number(figure?.Anchor.Y);
            Width = Number(node?.Frame.Width); Height = Number(node?.Frame.Height); Rotation = Number(node?.Rotation);
            Text = node?.Text ?? "";
            _fill = node?.Fill;
            Notify(nameof(FillLabel));

            static string Number(double? value) => value?.ToString("0.####", CultureInfo.CurrentCulture) ?? "";
        }

        private void InsertFigure(TextFigureKind kind)
        {
            if (kind is TextFigureKind.Group or TextFigureKind.Ink || _document is not { } text) return;
            var active = _owner.ReadNavigationRange(text)?.ParagraphId;
            var paragraph = text.Paragraphs.FirstOrDefault(item => item.Id == active && TextFigures.CanAnchor(item)) ?? text.Paragraphs.FirstOrDefault(TextFigures.CanAnchor);
            if (paragraph is null) { Status = "请保留一个可锚定图形的正文段落。"; return; }
            if (kind == TextFigureKind.Chart)
            {
                var chart = new SlideChart(WorksheetChartKind.Column, "季度趋势", ["第一季度", "第二季度", "第三季度", "第四季度"],
                    [new SlideChartSeries("实际", [34, 48, 43, 61]), new SlideChartSeries("目标", [30, 42, 50, 56])]);
                var chartNode = new TextFigureNode(Guid.NewGuid(), kind, new(0, 0, 340, 205), "季度趋势") { Chart = chart };
                var placement = new TextPictureAnchor(TextPictureHorizontalReference.Margin, TextPictureVerticalReference.Paragraph,
                    12, 16, Wrap: TextPictureWrap.TopAndBottom, AllowOverlap: false, ZOrder: NextLayer(text));
                Execute(new SetTextFigure(new(paragraph.Id, placement, chartNode)), chartNode.Id);
                if (Selected?.Figure.Root.Id == chartNode.Id && _owner._chartData is not null) SetDataOpen(true);
                return;
            }
            var draft = new TextFigureNode(Guid.NewGuid(), kind, new(0, 0, 128, kind == TextFigureKind.Connector ? 36 : 58),
                Fill: kind is TextFigureKind.Rectangle or TextFigureKind.Ellipse ? "#DAE8D8" : null,
                Stroke: kind == TextFigureKind.WordArt ? null : "#36635C", StrokeWidth: kind == TextFigureKind.Connector ? 2 : 1,
                Text: kind switch { TextFigureKind.TextBox => "编辑这段文字", TextFigureKind.WordArt => "艺术字", _ => "" },
                TextColor: kind == TextFigureKind.WordArt ? "#1D6959" : "#1D2C25", TextSize: kind == TextFigureKind.WordArt ? 26 : 16,
                TextAlignment: kind == TextFigureKind.WordArt ? ParagraphAlignment.Center : ParagraphAlignment.Left);
            var node = draft with { Name = new FigureRow(new(paragraph.Id, new(), draft)).Kind };
            var anchor = new TextPictureAnchor(TextPictureHorizontalReference.Margin, TextPictureVerticalReference.Paragraph,
                40 + text.Figures.Length % 6 * 18, 28 + text.Figures.Length % 6 * 20,
                Wrap: TextPictureWrap.InFrontOfText, ZOrder: NextLayer(text));
            Execute(new SetTextFigure(new(paragraph.Id, anchor, node)), node.Id);
        }

        private void ApplyFigure()
        {
            if (Selected?.Figure is not { } figure || !Parse(Width, out double width) || !Parse(Height, out double height) || !Parse(Rotation, out double angle))
            { Status = "请输入有效的尺寸和角度。"; return; }
            var anchor = figure.Anchor;
            if (!PositionReadOnly)
            {
                if (!Parse(X, out double x) || !Parse(Y, out double y)) { Status = "请输入有效的锚点坐标。"; return; }
                anchor = anchor with { X = Snap ? SnapPoint(x) : x, Y = Snap ? SnapPoint(y) : y };
            }
            var node = figure.Root with
            {
                Name = Name, Frame = figure.Root.Frame with { Width = width, Height = height }, Rotation = angle,
                Text = TextVisibility == Visibility.Visible ? Text : "", Fill = _fill
            };
            Execute(new SetTextFigure(figure with { Root = node, Anchor = anchor }), node.Id);

            static bool Parse(string value, out double number) => double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number) && double.IsFinite(number);
            static double SnapPoint(double value) => Math.Round(value / 6, MidpointRounding.AwayFromZero) * 6;
        }

        private void GroupSelection()
        {
            if (!CanPair) return;
            Guid id = Guid.NewGuid();
            Execute(new GroupTextFigures(id, [Selected!.Figure.Root.Id, Reference!.Figure.Root.Id], "组合"), id);
        }

        private void SetLayer(string? mode)
        {
            if (_document is not { } document || Selected?.Figure is not { } figure) return;
            var anchor = mode switch
            {
                "Front" => figure.Anchor with { Wrap = TextPictureWrap.InFrontOfText },
                "Behind" => figure.Anchor with { Wrap = TextPictureWrap.BehindText },
                "Square" => figure.Anchor with { Wrap = TextPictureWrap.Square },
                "Top" => figure.Anchor with { ZOrder = NextLayer(document) },
                "Bottom" => figure.Anchor with { ZOrder = 0 },
                _ => figure.Anchor
            };
            Execute(new SetTextFigure(figure with { Anchor = anchor }), figure.Root.Id);
        }

        private static uint NextLayer(TextDocument document) => Math.Min(uint.MaxValue - 1, document.Figures.Select(item => item.Anchor.ZOrder)
            .Concat(document.Paragraphs.SelectMany(item => item.Runs).Select(run => run.Picture?.Anchor?.ZOrder ?? 0)).DefaultIfEmpty().Max()) + 1;

        private void Execute(DocumentEdit edit, Guid? select = null)
        {
            if (_owner.Session is not { IsReadOnly: false } session || (edit is SetTextChart ? !CanEditChart : !CanEdit)) return;
            try
            {
                session.Execute(edit, "Desktop");
                Refresh(session.Snapshot);
                if (select.HasValue) RefreshRows(select);
                Status = "";
            }
            catch (Exception error) { Status = error.Message; }
        }

        private async Task LocateAsync(Guid? target, WordPagePoint? point)
        {
            if (!IsOpen || _owner.Session?.Snapshot is not { } snapshot) return;
            using var request = _locating.Begin();
            if (request is null) return;
            Status = "正在定位图形…";
            try
            {
                var layout = _layout ?? await DocumentOutput.LocateWordFiguresAsync(snapshot, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (!IsOpen || _owner.Session?.Snapshot != snapshot) return;
                    _layout = layout;
                    if (point is { } hit)
                    {
                        var page = layout.Placements.FirstOrDefault(item => item.Page == hit.Page);
                        var found = page is null ? null : layout.HitTest(hit.Page, hit.X * page.PageClip.Width, hit.Y * page.PageClip.Height);
                        if (found is { } picked)
                        {
                            Selected = Rows.FirstOrDefault(item => item.Figure.Root.Id == picked.FigureId);
                            Status = Selected is { } selected ? $"第 {hit.Page} 页 · {selected.Name}" : "";
                        }
                        else Status = "当前点没有图形。";
                    }
                    else if (layout.Placements.FirstOrDefault(item => item.Figure.Root.Id == target) is { } location)
                    {
                        if (!_owner.IsPageViewOpen) _owner.OpenPageView();
                        _owner._pageView?.NavigateOutlinePage(location.Page);
                        Status = $"第 {location.Page} 页 · {location.Figure.Root.Name}";
                    }
                    else Status = "当前版式中没有这个图形。";
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => Status = error.Message).ConfigureAwait(false);
            }
        }
    }
}
