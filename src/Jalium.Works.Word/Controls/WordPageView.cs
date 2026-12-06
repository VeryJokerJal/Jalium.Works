using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

internal readonly record struct WordPagePoint(int Page, double X, double Y);

/// <summary>Displays and optionally edits the Word document using fixed-page layout.</summary>
public sealed partial class WordPageView : Control, IDisposable
{
    private readonly PageTools _tools;
    private readonly LatestUiRequest _layoutRequest = new();
    private readonly LatestUiRequest _pageRequest = new();
    private WordPagePreview? _pages;
    private WordPrintJob? _printJob;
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
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CharacterTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(HighlightOption))]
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
        UnbindEditInput();
        UnbindCharacterFields();
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_PageSurface") is FrameworkElement surface)
            surface.DataContext = _tools;
        _pageInput = GetTemplateChild("PART_PageInput") as TextBox;
        _scroll = GetTemplateChild("PART_PageScroll") as ScrollViewer;
        if (_scroll is not null) _scroll.ScrollChanged += PageScrollChanged;
        _pageImage = GetTemplateChild("PART_PageImage") as Image;
        if (_pageInput is not null) _pageInput.KeyDown += PageNumberKey;
        if (_pageImage is not null) _pageImage.MouseLeftButtonDown += PressedPagePoint;
        BindEditInput();
        BindCharacterFields();
        QueueRestoredViewport();
    }

    internal int CurrentPageNumber => _page + 1;
    private int PageCount => _printJob?.SideCount ?? _pages?.PageCount ?? 0;

    internal WordPagePreview? GetPreparedPreview(DocumentSnapshot snapshot) =>
        ReferenceEquals(_snapshot, snapshot) && !_showHiddenText ? _pages : null;

    internal void ShowPreparedPreview(WordPrintJob job, int pageNumber)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _snapshot = null;
        ResetPages();
        _pages = job.Preview;
        _printJob = job;
        _ = RenderAsync(Math.Clamp(pageNumber, 1, PageCount) - 1);
    }

    internal void SetSnapshot(DocumentSnapshot? snapshot)
    {
        if (_disposed || ReferenceEquals(_snapshot, snapshot)) return;
        if (RefreshEditingSnapshot(snapshot)) return;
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

    private async Task LoadAsync(DocumentSnapshot snapshot, int page, TextRangePoint? focus = null, bool refreshEdit = false)
    {
        using var request = _layoutRequest.Begin();
        if (request is null) return;
        if (!refreshEdit) _tools.Message = "正在计算页面…";
        try
        {
            if (refreshEdit) await Task.Delay(68, request.Token).ConfigureAwait(false);
            var loaded = await WordSdk.BuildPagePreviewAsync(snapshot, request.Token, focus, _showHiddenText).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _pages = loaded;
                int requested = loaded.FocusPage is { } anchorPage ? anchorPage - 1 :
                    _outlinePage ?? (_restoredViewport is { } view ? PageIndex(view) : page);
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
    }

    private async Task RenderAsync(int page)
    {
        if (_pages is not { } pages) return;
        var job = _printJob;
        using var request = _pageRequest.Begin();
        if (request is null) return;
        if (_page != page)
        {
            _editComposition?.Cancel();
            FinishTextDrag();
            if (_editing) _textLayout = null;
            else ReplaceImage(null);
        }
        _page = page;
        UpdateNavigation();
        if (!_editing || _tools.PageImage is null) _tools.Message = "正在渲染页面…";
        try
        {
            var frame = await ReadFrameAsync(pages, job, page + 1, _zoom, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _tools.PageWidth = frame.Width;
                _tools.PageHeight = frame.Height;
                _textLayout = frame.TextLayout;
                if (!_restoreFormattingSelection.IsEmpty && _textLayout is { } layout)
                {
                    _multipleSelection = layout.SelectText(_restoreFormattingSelection);
                    _restoreFormattingSelection = [];
                }
                ReplaceImage(BitmapImage.FromDecodedImage(frame.Image));
                RestoreEditCaret();
                RefreshCharacterFormatting();
                _tools.RefreshEditing();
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

    private static async Task<PageFrame> ReadFrameAsync(WordPagePreview pages, WordPrintJob? job, int number, double zoom, CancellationToken token)
    {
        if (job is not { IsOriginalLayout: false })
        {
            var page = await pages.RenderPageAsync(number, zoom, token).ConfigureAwait(false);
            return new(new DecodedImage(page.RgbaPixels, page.PixelWidth, page.PixelHeight, page.PixelWidth * 4, NativePixelFormat.Rgba8),
                page.DisplayWidth, page.DisplayHeight, page.TextLayout);
        }
        var paper = job.Sides[number - 1].Paper;
        double scale = WordPagePreview.DisplayScale(paper.Width, zoom);
        double width = paper.Width * scale;
        var raster = await job.RenderPreviewAsync(number, width, token).ConfigureAwait(false);
        return new(new DecodedImage(raster.Pixels, raster.Width, raster.Height, raster.Width * 4, NativePixelFormat.Rgba8),
            width, paper.Height * scale, null);
    }

    private readonly record struct PageFrame(DecodedImage Image, double Width, double Height, WordPageTextLayout? TextLayout);

    private void Navigate(int page)
    {
        if (page < 0 || page >= PageCount || page == _page) return;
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

    private void PageScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        QueueRestoredViewport();
        _editComposition?.QueuePlacement();
    }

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
        if (_pageImage is not { ActualWidth: > 0, ActualHeight: > 0 } image || _tools.PageImage is null ||
            !_editing && _tools.Message.Length != 0) return;
        var point = args.GetPosition(image);
        if (!_editing && PagePointPressed?.Invoke(new(_page + 1, point.X / image.ActualWidth, point.Y / image.ActualHeight)) == true)
        {
            ClearTextSelection();
            args.Handled = true;
        }
        else if (BeginTextSelection(args)) args.Handled = true;
    }

    private void PageNumberKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || PageCount == 0 || _pageInput is null) return;
        if (int.TryParse(_pageInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int page) &&
            page > 0 && page <= PageCount)
        {
            if (page - 1 == _page && _tools.PageImage is not null) _tools.Message = "";
            BrowsePage(page - 1);
            UpdateNavigation();
            FocusPageInput();
        }
        else
        {
            _tools.Message = $"请输入 1 至 {PageCount:N0} 的页码。";
            _pageInput.SelectAll();
        }
        e.Handled = true;
    }

    private void NavigationKey(object sender, KeyEventArgs e)
    {
        if (_characterPanel?.IsKeyboardFocusWithin == true) return;
        if (HasInputComposition)
        {
            if (e.Key == Key.Escape) _editComposition!.Cancel();
            if (e.IsControlDown || e.Key is Key.Escape or Key.Tab or Key.Enter or Key.Back or Key.Delete or Key.F2 or
                Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
                e.Handled = true;
            return;
        }
        if (PageEditingKey(e))
        {
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.Escape:
                if (!CancelSelectionMode()) Dismissed?.Invoke(this, EventArgs.Empty);
                break;
            case Key.F2 when e.KeyboardModifiers == ModifierKeys.None && _selectionFocus is not null:
                Dismissed?.Invoke(this, EventArgs.Empty); break;
            case Key.C when (e.KeyboardModifiers & ModifierKeys.Control) != 0 &&
                _pageInput?.IsKeyboardFocusWithin != true && CanCopySelection:
                CopySelection(); break;
            case Key.PageUp: BrowsePage(_page - 1); break;
            case Key.PageDown: BrowsePage(_page + 1); break;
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
        _tools.ShowCopy = _printJob is not { IsOriginalLayout: false };
        _tools.SideDetails = "";
        if (_pages is { } layout)
        {
            int number = CurrentPageNumber;
            var side = _printJob?.Sides[number - 1];
            var paper = side?.Paper ?? SourcePaper(layout, number);
            const double millimetersPerPoint = 25.4 / 72;
            _tools.PageNumber = number.ToString(CultureInfo.InvariantCulture);
            _tools.PageCount = $"/  {PageCount:N0}";
            _tools.PageLabel = $"分页页面，第 {number} 页，共 {PageCount} 页";
            _tools.PaperSize = $"{paper.Width * millimetersPerPoint:0.##} × {paper.Height * millimetersPerPoint:0.##} mm";
            if (_printJob is { IsOriginalLayout: false } job && side is not null)
            {
                var pages = side.Slots.Select(slot => slot.SourcePage is { } source ? source.ToString(CultureInfo.CurrentCulture) : "空白");
                string label = job.Options.Layout == WordPrintLayout.Booklet
                    ? $"第 {side.SheetNumber} 张{(side.IsBack ? "反面" : "正面")} · "
                    : job.ShowsRevisionMarks ? "标记版 · " : "原文 · ";
                _tools.SideDetails = label + string.Join(" / ", pages);
                _tools.PageLabel = $"打印纸面，第 {number} 面，共 {PageCount} 面。{_tools.SideDetails}";
            }
        }
        else
        {
            _tools.PageNumber = "";
            _tools.PageCount = "";
            _tools.PageLabel = "分页页面";
            _tools.PaperSize = "";
        }
        _tools.UpdateCommands();
    }

    private static WordPrintPaper SourcePaper(WordPagePreview preview, int page)
    {
        var bounds = preview.GetPageBounds(page);
        return new(bounds.Width, bounds.Height);
    }

    private void ResetPages()
    {
        _layoutRequest.Cancel();
        _pageRequest.Cancel();
        StopPageEditing();
        ResetTextPage();
        _showHiddenText = false;
        _restoreFormattingSelection = [];
        ClearSearchRange();
        _tools.Character.NotifyHiddenVisibility();
        _pages = null;
        _printJob = null;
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
        EditingHost = null;
        UnbindEditInput();
        UnbindCharacterFields();
        if (_pageInput is not null) _pageInput.KeyDown -= PageNumberKey;
        if (_pageImage is not null) _pageImage.MouseLeftButtonDown -= PressedPagePoint;
        PreviewKeyDown -= NavigationKey;
        if (_scroll is not null) _scroll.ScrollChanged -= PageScrollChanged;
    }

    private sealed class PageTools : Bindable
    {
        private string _pageNumber = "", _pageCount = "", _pageLabel = "分页页面", _paperSize = "", _message = "";
        private BitmapImage? _image;
        private Geometry? _selectionGeometry, _caretGeometry, _rectangleGeometry, _searchGeometry;
        private double _width, _height;
        private string _sideDetails = "";
        private bool _showCopy = true;
        private readonly WordPageView _owner;
        private double _inputX, _inputY, _inputWidth = 80, _inputHeight = 24, _inputFontSize = 15;

        internal PageTools(WordPageView owner)
        {
            _owner = owner;
            Character = new CharacterTools(owner);
            ToggleEdit = new(owner.TogglePageEditing, () => owner._editing || owner.CanBeginEditing);
            Previous = new(() => owner.BrowsePage(owner._page - 1), () => owner._page > 0);
            Next = new(() => owner.BrowsePage(owner._page + 1), () => owner._page + 1 < owner.PageCount);
            Dismiss = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            ShowStatistics = new(() => owner.EditingHost?.ToggleStatistics(), () => StatisticsVisibility == Visibility.Visible);
            FindText = new(() => owner.EditingHost?.Find(), () => FindVisibility == Visibility.Visible);
            CopySelection = new(owner.CopySelection, () => owner.CanCopySelection);
            ToggleRectangle = new(owner.ToggleRectangleSelection, () => owner._textLayout is not null && PageImage is not null);
        }

        public CharacterTools Character { get; }
        public WorksCommand ToggleEdit { get; }
        public bool Editing => _owner._editing;
        public string EditLabel => Editing ? "结束分页编辑" : "编辑页面";
        public Visibility EditVisibility => UiState.Visible(_owner.EditingHost is not null &&
            _owner._snapshot is { } snapshot && _owner.EditingHost.CanEditFixedPage(snapshot));
        public Visibility InputVisibility => UiState.Visible(Editing);
        public double InputX { get => _inputX; set => Set(ref _inputX, value); }
        public double InputY { get => _inputY; set => Set(ref _inputY, value); }
        public double InputWidth { get => _inputWidth; set => Set(ref _inputWidth, value); }
        public double InputHeight { get => _inputHeight; set => Set(ref _inputHeight, value); }
        public double InputFontSize { get => _inputFontSize; set => Set(ref _inputFontSize, value); }

        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand ShowStatistics { get; }
        public WorksCommand FindText { get; }
        public Visibility FindVisibility => UiState.Visible(_owner._printJob is null && _owner.EditingHost is not null && _owner._snapshot is not null);
        public Visibility StatisticsVisibility => UiState.Visible(_owner._printJob is null && _owner.EditingHost?.CanShowStatistics == true);
        public WorksCommand CopySelection { get; }
        public WorksCommand ToggleRectangle { get; }
        public bool RectangularSelection => _owner._rectangleMode;
        public string RectangleSelectionName => RectangularSelection ? "结束矩形选区" : "矩形选区";
        public string CopyHint => _owner._multipleSelection is { IsEmpty: false } selection
            ? $"复制 {selection.Ranges.Length:N0} 段选区（Ctrl+C）" : "复制页面选区（Ctrl+C）";
        public Geometry? SelectionGeometry { get => _selectionGeometry; set => Set(ref _selectionGeometry, value); }
        public Geometry? SearchGeometry { get => _searchGeometry; set => Set(ref _searchGeometry, value); }
        public Geometry? CaretGeometry { get => _caretGeometry; set => Set(ref _caretGeometry, value); }
        public Geometry? RectangleGeometry { get => _rectangleGeometry; set => Set(ref _rectangleGeometry, value); }
        public string PageNumber { get => _pageNumber; set => Set(ref _pageNumber, value); }
        public string PageCount { get => _pageCount; set => Set(ref _pageCount, value); }
        public string PageLabel { get => _pageLabel; set => Set(ref _pageLabel, value); }
        public string PaperSize { get => _paperSize; set => Set(ref _paperSize, value); }
        public string SideDetails { get => _sideDetails; set => Set(ref _sideDetails, value); }
        internal bool ShowCopy
        {
            get => _showCopy;
            set { if (Set(ref _showCopy, value)) Notify(nameof(CopyVisibility)); }
        }
        public Visibility CopyVisibility => UiState.Visible(ShowCopy);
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
            RefreshEditing();
        }

        internal void RefreshSelectionMode()
        {
            Notify(nameof(RectangularSelection));
            Notify(nameof(RectangleSelectionName));
        }

        internal void RefreshSelectionCommands()
        {
            CopySelection.Requery();
            ToggleRectangle.Requery();
            Notify(nameof(CopyHint));
        }

        internal void RefreshEditing()
        {
            Notify(nameof(Editing)); Notify(nameof(EditLabel)); Notify(nameof(EditVisibility)); Notify(nameof(InputVisibility));
            ToggleEdit.Requery();
            Notify(nameof(StatisticsVisibility));
            ShowStatistics.Requery();
            Notify(nameof(FindVisibility));
            FindText.Requery();
            Character.EditingChanged();
        }
    }
}
