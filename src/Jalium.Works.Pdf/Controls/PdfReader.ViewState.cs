using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Pdf;

/// <summary>The zoom and fixed-page location of a PDF reader.</summary>
public sealed record PdfViewState(double Zoom, FixedPageViewport Page);

public partial class PdfReader
{
    private PdfViewState? _restoredView;

    /// <summary>Captures the active page, zoom and scroll offsets, including a placement waiting for authorization or layout.</summary>
    public PdfViewState? CaptureViewState() => _restoredView ?? (_pdf is null ? null :
        new(Zoom, new(_page + 1, _bitmap is null ? default : EditorViewport.Capture(_scroll))));

    /// <summary>Restores a view of the current session when the reader can display the requested page.</summary>
    public bool RestoreViewState(PdfViewState view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (_disposed || Session is null) return false;
        _pendingDestination = null;
        _restoredView = view;
        double priorZoom = Zoom;
        Zoom = view.Zoom;
        _restoredView = view with { Zoom = Zoom };
        if (priorZoom == Zoom && _pdf is { } pdf) _ = RenderAsync(PageForView(pdf.PageCount));
        return true;
    }

    private int PageForView(int count) => _restoredView is { } view ? Math.Clamp(view.Page.PageNumber, 1, count) - 1 : _page;

    private void BindViewScroll(ScrollViewer? scroll)
    {
        if (_scroll is not null) _scroll.ScrollChanged -= ViewScrollChanged;
        _scroll = scroll;
        if (_scroll is not null) _scroll.ScrollChanged += ViewScrollChanged;
        QueueRestoredView();
    }

    private void ViewScrollChanged(object sender, ScrollChangedEventArgs e) => QueueRestoredView();

    private void QueueRestoredView()
    {
        if (_restoredView is not null) _ = Dispatcher.BeginInvoke(ApplyRestoredView);
    }

    private void ApplyRestoredView()
    {
        if (_restoredView is not { } view || _bitmap is null || _tools.Message.Length != 0 ||
            _scroll is not { } scroll) return;
        scroll.UpdateLayout();
        if (!EditorViewport.CanApply(scroll)) return;
        _restoredView = null;
        view.Page.Scroll.Apply(scroll);
    }
}
