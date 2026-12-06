using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Controls;
using Jalium.UI.Threading;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Pdf;

/// <summary>Selects how the PDF page is scaled in the reading area.</summary>
public enum PdfZoomMode
{
    Manual,
    FitWidth,
    FitPage
}

/// <summary>The manual zoom and fixed-page location of a PDF reader.</summary>
public sealed record PdfViewState(double Zoom, FixedPageViewport Page)
{
    /// <summary>The mode used by the reader when this view was saved.</summary>
    public PdfZoomMode ZoomMode { get; init; }

    /// <summary>The displayed zoom at which the page scroll offsets were captured.</summary>
    public double? PageViewZoom { get; init; }

    /// <summary>The palette used to display the pages when this view was captured.</summary>
    public PdfReadingTheme ReadingTheme { get; init; }
}

[TemplatePart(Name = "PART_PdfScroll", Type = typeof(ScrollViewer))]
[TemplatePart(Name = "PART_PdfPaper", Type = typeof(Border))]
public partial class PdfReader
{
    private PdfViewState? _restoredView;
    private readonly DispatcherTimer _fitTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private FixedPdfPreview? _requestedPreview;
    private ScrollViewerAutomationPeer? _scrollPeer;
    private Border? _pagePaper;
    private double? _renderedZoom;
    private double _lastDisplayedZoom = 1;
    private int _renderedPage = -1;
    private bool _restoringView;
    private bool _rendering;

    /// <summary>Identifies the PDF reading zoom mode dependency property.</summary>
    public static readonly DependencyProperty ZoomModeProperty = DependencyProperty.Register(nameof(ZoomMode), typeof(PdfZoomMode),
        typeof(PdfReader), new PropertyMetadata(PdfZoomMode.Manual, (owner, _) => ((PdfReader)owner).ZoomModeChanged(),
            (_, value) => value is PdfZoomMode.Manual or PdfZoomMode.FitWidth or PdfZoomMode.FitPage ? value : PdfZoomMode.Manual));

    /// <summary>Gets or sets the viewport mode. Zoom remains the remembered manual magnification.</summary>
    public PdfZoomMode ZoomMode { get => (PdfZoomMode)GetValue(ZoomModeProperty)!; set => SetValue(ZoomModeProperty, value); }

    /// <summary>Gets the magnification currently displayed, including fit modes.</summary>
    public double DisplayedZoom => _renderedZoom ?? Zoom;

    /// <summary>Raised when the displayed magnification changes.</summary>
    public event EventHandler? DisplayedZoomChanged;

    protected override AutomationPeer OnCreateAutomationPeer() => new ReadingPeer(this);

    private sealed class ReadingPeer(PdfReader owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override string GetClassNameCore() => nameof(PdfReader);
        protected override string GetNameCore() => "PDF 阅读区域";
        protected override object? GetPatternCore(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Scroll && owner._scroll is { } scroll
                ? owner._scrollPeer ??= new ScrollViewerAutomationPeer(scroll)
                : base.GetPatternCore(patternInterface);
    }

    /// <summary>Captures the active page, zoom and scroll offsets, including a placement waiting for authorization or layout.</summary>
    public PdfViewState? CaptureViewState() => _restoredView ?? (_pdf is null ? null :
        new(Zoom, new(_page + 1, _bitmap is null ? default : EditorViewport.Capture(_scroll)))
        {
            ZoomMode = ZoomMode,
            PageViewZoom = _bitmap is null ? null : _renderedZoom,
            ReadingTheme = ReadingTheme
        });

    /// <summary>Restores a view of the current session when the reader can display the requested page.</summary>
    public bool RestoreViewState(PdfViewState view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (_disposed || Session is null) return false;
        _pendingDestination = null;
        _fitTimer.Stop();
        _restoringView = true;
        try
        {
            Zoom = view.Zoom;
            ZoomMode = view.ZoomMode;
            ReadingTheme = view.ReadingTheme;
            double capturedZoom = view.PageViewZoom is >= FixedPdfPreview.MinimumFitZoom and <= FixedPdfPreview.MaximumFitZoom
                ? view.PageViewZoom.Value : Zoom;
            _restoredView = view with { Zoom = Zoom, ZoomMode = ZoomMode, PageViewZoom = capturedZoom, ReadingTheme = ReadingTheme };
        }
        finally { _restoringView = false; }
        if (_pdf is { } pdf) _ = RenderAsync(PageForView(pdf.PageCount));
        else NotifyDisplayedZoom();
        return true;
    }

    private int PageForView(int count) => _restoredView is { } view ? Math.Clamp(view.Page.PageNumber, 1, count) - 1 : _page;

    private void BindViewScroll(ScrollViewer? scroll)
    {
        _fitTimer.Stop();
        if (_scroll is not null) _scroll.ScrollChanged -= ViewScrollChanged;
        _scroll = scroll;
        _scrollPeer = null;
        if (_scroll is not null) _scroll.ScrollChanged += ViewScrollChanged;
        QueueFitRefresh();
        QueuePlacement();
    }

    private void ViewScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange != 0 || (ZoomMode == PdfZoomMode.FitPage && e.ViewportHeightChange != 0))
            QueueFitRefresh();
        QueuePlacement();
    }

    private void QueuePlacement()
    {
        if ((_restoredView is not null || _pendingDestination is not null) && !_rendering)
            _ = Dispatcher.BeginInvoke(() =>
            {
                ApplyPendingDestination();
                ApplyRestoredView();
            });
    }

    private void QueueFitRefresh()
    {
        if (_disposed || _pdf is null || ZoomMode == PdfZoomMode.Manual || _scroll is not { ViewportWidth: > 0 }) return;
        _fitTimer.Stop();
        _fitTimer.Start();
    }

    private void OnFitTimer(object? sender, EventArgs e)
    {
        _fitTimer.Stop();
        RefreshScale();
    }

    private void ZoomModeChanged()
    {
        _tools.RefreshZoomMode();
        if (_restoringView || _disposed) return;
        _fitTimer.Stop();
        if (_restoredView is { } view) _restoredView = view with { ZoomMode = ZoomMode };
        RefreshScale();
    }

    protected override void OnZoomChanged()
    {
        if (_restoringView || _disposed) return;
        if (_restoredView is { } view) _restoredView = view with { Zoom = Zoom };
        RefreshScale();
        NotifyDisplayedZoom();
    }

    private void RefreshScale()
    {
        if (DisplayPageCount > 0 && _requestedPreview != PreviewRequest())
            _ = RenderAsync(PageForView(DisplayPageCount), scaleOnly: true);
    }

    private void NotifyDisplayedZoom()
    {
        _tools.NotifyZoomValue();
        double zoom = DisplayedZoom;
        if (zoom == _lastDisplayedZoom) return;
        _lastDisplayedZoom = zoom;
        DisplayedZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    private FixedPdfPreview PreviewRequest()
    {
        if (ZoomMode == PdfZoomMode.Manual || _pdf is null ||
            _scroll is not { ViewportWidth: > 0, ViewportHeight: > 0 } scroll)
            return new(Zoom);

        var insets = PageInsets();
        double width = Math.Floor(scroll.ViewportWidth - insets.Left - insets.Right - 1);
        double height = Math.Floor(scroll.ViewportHeight - insets.Top - insets.Bottom - 1);
        if (width <= 0 || (ZoomMode == PdfZoomMode.FitPage && height <= 0)) return new(Zoom);
        return new(1, width, ZoomMode == PdfZoomMode.FitPage ? height : 0);
    }

    private Thickness PageInsets()
    {
        if (_pagePaper is not { } paper) return default;
        var margin = paper.Margin;
        var border = paper.BorderThickness;
        var padding = paper.Padding;
        return new(margin.Left + border.Left + padding.Left, margin.Top + border.Top + padding.Top,
            margin.Right + border.Right + padding.Right, margin.Bottom + border.Bottom + padding.Bottom);
    }

    private void PreserveReadingPosition(int page, double zoom)
    {
        if (_restoredView is not null || _pendingDestination is not null || _bitmap is null || _renderedPage != page ||
            _renderedZoom is not { } priorZoom || priorZoom == zoom)
            return;
        _restoredView = new(Zoom, new(page + 1, EditorViewport.Capture(_scroll)))
        {
            ZoomMode = ZoomMode,
            PageViewZoom = priorZoom,
            ReadingTheme = ReadingTheme
        };
    }

    private void ApplyRestoredView()
    {
        if (_restoredView is not { } view || _rendering || _renderedPage != _page ||
            _bitmap is null || _tools.Message.Length != 0 || _scroll is not { } scroll)
            return;
        if (!LayoutForPlacement(scroll)) return;
        _restoredView = null;
        double ratio = view.PageViewZoom is > 0 ? DisplayedZoom / view.PageViewZoom.Value : 1;
        var insets = PageInsets();
        view.Page.Scroll.Rescale(ratio, insets.Left, insets.Top).Apply(scroll);
    }

    private bool LayoutForPlacement(ScrollViewer scroll)
    {
        scroll.UpdateLayout();
        if (!EditorViewport.CanApply(scroll)) return false;
        if (_requestedPreview == PreviewRequest()) return true;
        QueueFitRefresh();
        return false;
    }

    private sealed partial class ReaderTools
    {
        public WorksCommand ManualZoomCommand { get; }
        public WorksCommand FitWidthCommand { get; }
        public WorksCommand FitPageCommand { get; }
        public bool ManualZoom => _owner.ZoomMode == PdfZoomMode.Manual;
        public bool FitsWidth => _owner.ZoomMode == PdfZoomMode.FitWidth;
        public bool FitsPage => _owner.ZoomMode == PdfZoomMode.FitPage;
        public string ZoomValue => $"{_owner.DisplayedZoom:P0}";

        internal void RefreshZoomMode()
        {
            Notify(nameof(ManualZoom));
            Notify(nameof(FitsWidth));
            Notify(nameof(FitsPage));
        }

        internal void NotifyZoomValue() => Notify(nameof(ZoomValue));
    }
}
