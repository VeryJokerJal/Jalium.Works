using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

internal readonly record struct WordPagePoint(int Page, double X, double Y);

/// <summary>The read-only fixed-page part hosted by the Word editor template.</summary>
public sealed partial class WordPageView : Control, IDisposable
{
    private readonly PageTools _tools;
    private readonly LatestUiRequest _layoutRequest = new();
    private readonly LatestUiRequest _pageRequest = new();
    private FixedPdfPages? _pages;
    private DocumentSnapshot? _snapshot;
    private TextBox? _pageInput;
    private Image? _pageImage;
    private ScrollViewer? _scroll;
    private int _page;
    private int? _outlinePage;
    private FixedPageViewport? _restoredViewport;
    private double _zoom = 1;
    private bool _disposed;

    static WordPageView() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordPageView),
        new FrameworkPropertyMetadata(typeof(WordPageView)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PageTools))]
    public WordPageView()
    {
        _tools = new PageTools(this);
        DataContext = _tools;
        PreviewKeyDown += NavigationKey;
    }

    internal event EventHandler? Dismissed;
    internal event Func<WordPagePoint, bool>? PagePointPressed;

    public override void OnApplyTemplate()
    {
        if (_scroll is not null) _scroll.ScrollChanged -= PageScrollChanged;
        if (_pageInput is not null) _pageInput.KeyDown -= PageNumberKey;
        if (_pageImage is not null) _pageImage.MouseLeftButtonDown -= PressedPagePoint;
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_PageSurface") is FrameworkElement surface)
            surface.DataContext = _tools;
        _pageInput = GetTemplateChild("PART_PageInput") as TextBox;
        _scroll = GetTemplateChild("PART_PageScroll") as ScrollViewer;
        if (_scroll is not null) _scroll.ScrollChanged += PageScrollChanged;
        _pageImage = GetTemplateChild("PART_PageImage") as Image;
        if (_pageInput is not null) _pageInput.KeyDown += PageNumberKey;
        if (_pageImage is not null) _pageImage.MouseLeftButtonDown += PressedPagePoint;
        QueueRestoredViewport();
    }

    internal void SetSnapshot(DocumentSnapshot? snapshot)
    {
        if (_disposed || ReferenceEquals(_snapshot, snapshot)) return;
        int page = _snapshot?.Document.Id == snapshot?.Document.Id ? _page : 0;
        _snapshot = snapshot;
        ResetPages();
        if (snapshot is not null) _ = LoadAsync(snapshot, page);
    }

    internal void SetZoom(double zoom)
    {
        if (_disposed || zoom == _zoom) return;
        _zoom = zoom;
        if (_pages is not null) _ = RenderAsync(_page);
    }

    private async Task LoadAsync(DocumentSnapshot snapshot, int page)
    {
        using var request = _layoutRequest.Begin();
        if (request is null) return;
        _tools.Message = "正在计算页面…";
        FixedPdfPages? opened = null;
        try
        {
            var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Jalium Works", request.Token).ConfigureAwait(false);
            var loaded = await FixedPdfPages.OpenAsync(pdf.Bytes, request.Token).ConfigureAwait(false);
            opened = loaded;
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _pages = loaded;
                opened = null;
                int requested = _outlinePage ?? (_restoredViewport is { } view ? PageIndex(view) : page);
                _outlinePage = null;
                _ = RenderAsync(Math.Min(requested, loaded.PageCount - 1));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
                _tools.Message = $"无法打开页面视图。{error.Message}").ConfigureAwait(false);
        }
        finally { opened?.Dispose(); }
    }

    private async Task RenderAsync(int page)
    {
        if (_pages is not { } pages) return;
        using var request = _pageRequest.Begin();
        if (request is null) return;
        if (_page != page)
        {
            FinishTextDrag();
            _textPageRequest.Cancel();
            ReplaceImage(null);
        }
        _page = page;
        if (_textLayout?.PageNumber != page + 1 && _snapshot is { } snapshot) _ = LoadTextPageAsync(snapshot, page);
        UpdateNavigation();
        _tools.Message = "正在渲染页面…";
        try
        {
            var frame = await pages.RenderPreviewAsync(page, _zoom, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                var image = BitmapImage.FromDecodedImage(frame.Image);
                _tools.PageWidth = frame.DisplaySize.Width;
                _tools.PageHeight = frame.DisplaySize.Height;
                ReplaceImage(image);
                _tools.Message = "";
                ApplyRestoredViewport();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
                _tools.Message = $"当前页无法显示。{error.Message}").ConfigureAwait(false);
        }
    }

    private void Navigate(int page)
    {
        if (_pages is null || page < 0 || page >= _pages.PageCount || page == _page) return;
        _restoredViewport = null;
        _scroll?.ScrollToVerticalOffset(0);
        _scroll?.ScrollToHorizontalOffset(0);
        _ = RenderAsync(page);
    }

    internal void NavigateOutlinePage(int pageNumber)
    {
        if (_snapshot is null || pageNumber < 1) return;
        _restoredViewport = null;
        if (_pages is null) _outlinePage = pageNumber - 1;
        else Navigate(pageNumber - 1);
    }

    internal FixedPageViewport CaptureViewport() => _restoredViewport ?? new(_page + 1, EditorViewport.Capture(_scroll));

    internal void RestoreViewport(FixedPageViewport view)
    {
        if (_snapshot is null) return;
        _outlinePage = null;
        _restoredViewport = view;
        if (_pages is not null) _ = RenderAsync(PageIndex(view));
    }

    private int PageIndex(FixedPageViewport view) => Math.Clamp(view.PageNumber, 1, _pages!.PageCount) - 1;

    private void PageScrollChanged(object sender, ScrollChangedEventArgs e) => QueueRestoredViewport();

    private void QueueRestoredViewport()
    {
        if (_restoredViewport.HasValue) _ = Dispatcher.BeginInvoke(ApplyRestoredViewport);
    }

    private void ApplyRestoredViewport()
    {
        if (_restoredViewport is not { } view || _tools.PageImage is null || _tools.Message.Length != 0 ||
            _scroll is not { } scroll) return;
        scroll.UpdateLayout();
        if (!EditorViewport.CanApply(scroll)) return;
        _restoredViewport = null;
        view.Scroll.Apply(scroll);
    }

    private void PressedPagePoint(object sender, MouseButtonEventArgs args)
    {
        if (_pageImage is not { ActualWidth: > 0, ActualHeight: > 0 } image || _tools.PageImage is null || _tools.Message.Length != 0) return;
        var point = args.GetPosition(image);
        if (PagePointPressed?.Invoke(new(_page + 1, point.X / image.ActualWidth, point.Y / image.ActualHeight)) == true)
        {
            ClearTextSelection();
            args.Handled = true;
        }
        else if (BeginTextSelection(args)) args.Handled = true;
    }

    private void PageNumberKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _pages is not { } pages || _pageInput is null) return;
        if (int.TryParse(_pageInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int page) &&
            page > 0 && page <= pages.PageCount)
        {
            if (page - 1 == _page && _tools.PageImage is not null) _tools.Message = "";
            Navigate(page - 1);
            UpdateNavigation();
            Focus();
        }
        else
        {
            _tools.Message = $"请输入 1 至 {pages.PageCount:N0} 的页码。";
            _pageInput.SelectAll();
        }
        e.Handled = true;
    }

    private void NavigationKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Dismissed?.Invoke(this, EventArgs.Empty); break;
            case Key.F2 when e.KeyboardModifiers == ModifierKeys.None && _selectionFocus is not null:
                Dismissed?.Invoke(this, EventArgs.Empty); break;
            case Key.C when (e.KeyboardModifiers & ModifierKeys.Control) != 0 &&
                _pageInput?.IsKeyboardFocusWithin != true && CanCopySelection:
                CopySelection(); break;
            case Key.PageUp: Navigate(_page - 1); break;
            case Key.PageDown: Navigate(_page + 1); break;
            default: return;
        }
        e.Handled = true;
    }

    private void ReplaceImage(BitmapImage? image)
    {
        var previous = _tools.PageImage;
        _tools.PageImage = image;
        UpdateTextSelection();
        previous?.Dispose();
    }

    private void UpdateNavigation()
    {
        _tools.PageNumber = _pages is null ? "" : (_page + 1).ToString(CultureInfo.InvariantCulture);
        _tools.PageCount = _pages is { } pages ? $"/  {pages.PageCount:N0}" : "";
        _tools.PageLabel = _pages is { } pdf ? $"分页页面，第 {_page + 1} 页，共 {pdf.PageCount} 页" : "分页页面";
        _tools.UpdateCommands();
    }

    private void ResetPages()
    {
        _layoutRequest.Cancel();
        _pageRequest.Cancel();
        ResetTextPage();
        _pages?.Dispose();
        _pages = null;
        _page = 0;
        _outlinePage = null;
        _restoredViewport = null;
        ReplaceImage(null);
        _scroll?.ScrollToVerticalOffset(0);
        _scroll?.ScrollToHorizontalOffset(0);
        _tools.Message = "";
        UpdateNavigation();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _snapshot = null;
        ResetPages();
        _layoutRequest.Dispose();
        _pageRequest.Dispose();
        _textPageRequest.Dispose();
        if (_pageInput is not null) _pageInput.KeyDown -= PageNumberKey;
        if (_pageImage is not null) _pageImage.MouseLeftButtonDown -= PressedPagePoint;
        PreviewKeyDown -= NavigationKey;
        if (_scroll is not null) _scroll.ScrollChanged -= PageScrollChanged;
    }

    private sealed class PageTools : Bindable
    {
        private string _pageNumber = "", _pageCount = "", _pageLabel = "分页页面", _message = "";
        private BitmapImage? _image;
        private Geometry? _selectionGeometry, _caretGeometry;
        private double _width, _height;

        internal PageTools(WordPageView owner)
        {
            Previous = new(() => owner.Navigate(owner._page - 1), () => owner._page > 0);
            Next = new(() => owner.Navigate(owner._page + 1), () => owner._pages is { } pages && owner._page + 1 < pages.PageCount);
            Dismiss = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            CopySelection = new(owner.CopySelection, () => owner.CanCopySelection);
        }

        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand CopySelection { get; }
        public Geometry? SelectionGeometry { get => _selectionGeometry; set => Set(ref _selectionGeometry, value); }
        public Geometry? CaretGeometry { get => _caretGeometry; set => Set(ref _caretGeometry, value); }
        public string PageNumber { get => _pageNumber; set => Set(ref _pageNumber, value); }
        public string PageCount { get => _pageCount; set => Set(ref _pageCount, value); }
        public string PageLabel { get => _pageLabel; set => Set(ref _pageLabel, value); }
        public double PageWidth { get => _width; set => Set(ref _width, value); }
        public double PageHeight { get => _height; set => Set(ref _height, value); }
        public BitmapImage? PageImage
        {
            get => _image;
            set { if (Set(ref _image, value)) Notify(nameof(ImageVisibility)); }
        }
        public Visibility ImageVisibility => UiState.Visible(PageImage is not null);
        public string Message
        {
            get => _message;
            set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }
        public Visibility MessageVisibility => UiState.Visible(Message.Length > 0);

        internal void UpdateCommands()
        {
            Previous.Requery();
            Next.Requery();
        }
    }
}
