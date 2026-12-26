using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public partial class PdfReader : DocumentPane
{
    private readonly ReaderTools _tools;
    private readonly LatestUiRequest _opening = new();
    private readonly LatestUiRequest _render = new();
    private readonly LatestUiRequest _search = new();
    private readonly LatestUiRequest _copy = new();
    private FixedPdfPages? _pdf;
    private PrintedPages? _printedPages;
    private ModelPdf? _model;
    private BitmapImage? _bitmap;
    private TextBox? _searchBox;
    private TextBox? _pageBox;
    private ScrollViewer? _scroll;
    private PdfPageOrganizer? _organizer;
    private int _page;
    private bool _disposed;

    static PdfReader() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfReader), new FrameworkPropertyMetadata(typeof(PdfReader)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReaderTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReaderHit))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PageTextCue))]
    public PdfReader() : base(DocumentKind.Pdf)
    {
        _tools = new ReaderTools(this);
        TemplateState = _tools;
        _fitTimer.Tick += OnFitTimer;
        PreviewKeyDown += StepFindShortcut;
    }

    public static readonly DependencyProperty IsPageOrganizationEnabledProperty = DependencyProperty.Register(
        nameof(IsPageOrganizationEnabled), typeof(bool), typeof(PdfReader), new PropertyMetadata(true, (owner, _) =>
            ((PdfReader)owner).UpdateOrganizer()));

    public bool IsPageOrganizationEnabled
    {
        get => (bool)GetValue(IsPageOrganizationEnabledProperty)!;
        set => SetValue(IsPageOrganizationEnabledProperty, value);
    }

    public event EventHandler<string>? PageCopySaved;
    internal int CurrentPageNumber => _page + 1;
    private int DisplayPageCount => _printedPages?.Count ?? _pdf?.PageCount ?? 0;

    internal void ShowPrintedPages(int count, Func<int, double, CancellationToken, Task<FixedPdfFrame>> render,
        Action<int>? pageChanged = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentNullException.ThrowIfNull(render);
        ResetDocument();
        _printedPages = new(count, render, pageChanged);
        _ = RenderAsync(0);
    }

    internal void ClearPrintedPages()
    {
        if (_printedPages is not null) ResetDocument();
    }

    internal event Action<int>? ReviewPageChanged;

    public override void OnApplyTemplate()
    {
        if (_pageBox is not null) _pageBox.KeyDown -= PageKey;
        if (_searchBox is not null) _searchBox.KeyDown -= SearchKey;
        DetachOrganizer();
        DetachAccess();
        DetachForms();
        DetachContentEdit();
        DetachOcr();
        DetachTextSelection();
        DetachRedaction();
        DetachAnnotations();
        DetachPageLinks();
        DetachNavigation();
        DetachSignatures();
        base.OnApplyTemplate();
        if (_disposed) return;
        _pageBox = GetTemplateChild("PART_PdfPage") as TextBox;
        _searchBox = GetTemplateChild("PART_PdfSearch") as TextBox;
        _pagePaper = GetTemplateChild("PART_PdfPaper") as Border;
        BindViewScroll(GetTemplateChild("PART_PdfScroll") as ScrollViewer);
        _organizer = GetTemplateChild("PART_PdfOrganizer") as PdfPageOrganizer;
        AttachNavigation();
        AttachPageLinks();
        AttachSignatures();
        AttachAnnotations();
        AttachForms();
        AttachContentEdit();
        AttachOcr();
        AttachRedaction();
        AttachTextSelection();
        AttachAccess();
        if (_pageBox is not null) _pageBox.KeyDown += PageKey;
        if (_searchBox is not null) _searchBox.KeyDown += SearchKey;
        if (_organizer is { } organizer)
        {
            organizer.Dismissed += DismissOrganizer;
            organizer.CopySaved += CopyOrganizedPdf;
        }
        UpdateOrganizer();
    }

    private void DismissOrganizer(object? sender, EventArgs e) => _tools.OrganizationVisible = false;
    private void CopyOrganizedPdf(object? sender, string path)
    {
        Report?.Invoke("已保存页面整理副本。");
        PageCopySaved?.Invoke(this, path);
    }

    private void DetachOrganizer()
    {
        if (_organizer is not { } organizer) return;
        organizer.Dismissed -= DismissOrganizer;
        organizer.CopySaved -= CopyOrganizedPdf;
        organizer.Dispose();
        _organizer = null;
    }

    private void UpdateOrganizer()
    {
        var available = !_disposed && !IsProtected && IsPageOrganizationEnabled && _organizer is not null;
        _tools.OrganizationAvailable = available;
        if (!available) _tools.OrganizationVisible = false;
        _organizer?.SetSource(available && _pdf is not null ? _model : null, Session?.Path, available ? _pdf?.PageCount ?? 0 : 0);
        _organizer?.SetActivePage(_page + 1);
    }

    protected override void SessionChanged()
    {
        if (!_disposed)
            ResetDocument();
    }

    protected override void Refresh(DocumentSnapshot snapshot)
    {
        if (_disposed || snapshot.Document is not ModelPdf model || ReferenceEquals(model, _model))
            return;
        if (_model is not null) ResetDocument();
        _model = model;
        _ = LoadAsync(model);
    }

    private void ResetDocument()
    {
        _restoredView = null;
        _fitTimer.Stop();
        _requestedPreview = null;
        _renderedPage = -1;
        _renderedZoom = null;
        _rendering = false;
        _opening.Cancel();
        _render.Cancel();
        _search.Cancel();
        _copy.Cancel();
        ResetTextSelection();
        DismissAnnotations();
        _readOnlySearchReview = false;
        ResetForms();
        DismissContentEdit();
        ResetOcr();
        ResetRedaction();
        DismissTextRecovery();
        ResetNavigation();
        ResetPageLinks();
        ResetSignatures();
        ResetAccess();
        var previous = _pdf;
        _pdf = null;
        _printedPages = null;
        _model = null;
        _page = 0;
        ReplaceBitmap(null);
        _tools.Message = "";
        _tools.ClearSearchResults();
        _tools.SearchStatus = "";
        NotifyPage();
        UpdateOrganizer();
        NotifyDisplayedZoom();
        previous?.Dispose();
    }

    private async Task LoadAsync(ModelPdf model, ReadOnlyMemory<char>? password = null)
    {
        using var request = _opening.Begin();
        if (request is null) return;
        if (password.HasValue) _tools.ShowSecurity(true, true, "正在验证口令…", "");
        else _tools.Message = "正在打开 PDF…";
        FixedPdfPages? loaded = null;
        PdfReadAccess? authorized = null;
        try
        {
            long revision = PreviewSourceRevision ?? Session?.Snapshot.Revision ?? 0;
            authorized = await PdfReadAccess.OpenAsync(model.Bytes, password, request.Token, revision).ConfigureAwait(false);
            loaded = await FixedPdfPages.OpenAsync(model.Bytes, authorized.ReadPassword(),
                authorized.Info.IsEncrypted && !authorized.Info.MayPrintHighQuality, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _pdf = loaded;
                loaded = null;
                _access = authorized;
                authorized = null;
                _tools.ShowSecurity(false, false, "", PermissionSummary(_access!.Info));
                UpdateOrganizer();
                _ = RenderAsync(OpeningPage(_pdf.PageCount));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (PdfAccessException error) when (error.Error is PdfAccessError.PasswordRequired or PdfAccessError.InvalidPassword)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _tools.Message = "";
                _tools.ShowSecurity(true, false, error.Error == PdfAccessError.InvalidPassword ? "口令不正确，请重试。" : "", "");
                UpdateOrganizer();
                NotifyPage();
                _passwordBox?.Focus();
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (password.HasValue)
                {
                    _tools.ShowSecurity(true, false, "当前系统无法显示此 PDF 的加密配置。", "");
                    _passwordBox?.Focus();
                }
                else
                {
                    _tools.Message = "无法打开此 PDF。";
                    Report?.Invoke(error is COMException ? "PDF 已损坏或使用了系统无法打开的格式。" : error.Message);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            loaded?.Dispose();
            authorized?.Dispose();
        }
    }

    private async Task RenderAsync(int page, bool scaleOnly = false)
    {
        var printed = _printedPages;
        var pdf = _pdf;
        if (page < 0 || page >= (printed?.Count ?? pdf?.PageCount ?? 0))
            return;
        if (_pendingTextHit is { PageNumber: int target } && target != page + 1) _pendingTextHit = null;
        if (_pendingAnnotationHit is { Location.PageNumber: int mark } && mark != page + 1) _pendingAnnotationHit = null;
        using var request = _render.Begin();
        if (request is null) return;
        var preview = PreviewRequest();
        var theme = printed is null && !IsPrintPreview ? ReadingTheme : PdfReadingTheme.Original;
        _requestedPreview = preview;
        _rendering = true;
        if (_page != page)
        {
            scaleOnly = false;
            CancelReviewPlacement();
            SetAnnotationCue(null);
            _copy.Cancel();
            ResetTextSelection();
            ResetPageLinks();
            ReplaceBitmap(null);
            _organizer?.SetActivePage(page + 1);
        }
        _page = page;
        if (!scaleOnly) NotifyPage();
        if (_bitmap is null) _tools.Message = "正在渲染页面…";
        try
        {
            var frame = await (printed is not null
                ? printed.Render(page, preview.Zoom, request.Token)
                : pdf!.RenderPreviewAsync(page, preview, request.Token)).ConfigureAwait(false);
            var pixels = theme == PdfReadingTheme.Original ? frame.Image :
                await Task.Run(() => ApplyReadingTheme(frame.Image, theme, request.Token), request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                var image = BitmapImage.FromDecodedImage(pixels);
                double zoom = printed is null ? frame.Zoom : preview.Zoom;
                PreserveReadingPosition(page, zoom);
                _renderedPage = page;
                _renderedZoom = zoom;
                _rendering = false;
                _tools.PageWidth = frame.DisplaySize.Width;
                _tools.PageHeight = frame.DisplaySize.Height;
                ReplaceBitmap(image);
                _tools.Message = "";
                ApplyPendingDestination();
                ApplyRestoredView();
                LoadPageLinks();
                LoadTextPage();
                NotifyDisplayedZoom();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _rendering = false;
                _requestedPreview = null;
                _tools.Message = "当前页无法渲染。";
                Report?.Invoke(error.Message);
            }).ConfigureAwait(false);
        }
    }

    private void ReplaceBitmap(BitmapImage? image)
    {
        var previous = _bitmap;
        _bitmap = image;
        _tools.PageImage = image;
        _tools.NotifySearchGeometry();
        _tools.NotifyTextSelectionGeometry();
        _tools.PageLinksChanged();
        previous?.Dispose();
    }

    private void Navigate(int next)
    {
        if (next == _page || next < 0 || next >= DisplayPageCount)
            return;
        _pendingDestination = null;
        _restoredView = null;
        _scroll?.ScrollToHorizontalOffset(0);
        _scroll?.ScrollToVerticalOffset(0);
        _ = RenderAsync(next);
    }

    private void NotifyPage()
    {
        _tools.PageNumber = (_page + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        int count = DisplayPageCount;
        _tools.PageCount = $"/  {count}";
        SetStatus(count == 0 ? "" : $"第 {_page + 1} / {count} 页");
        _navigationPane?.SetActivePage(_page + 1);
        OpenPendingAnnotation();
        RefreshAnnotations();
        RefreshOcr();
        RefreshRedaction();
        RefreshContentEdit();
        _tools.NotifySearchGeometry();
        _tools.Requery();
        if (_pdf is not null) ReviewPageChanged?.Invoke(_page + 1);
        _printedPages?.PageChanged?.Invoke(_page + 1);
    }

    public override void Find()
    {
        if (_disposed) return;
        if (!MayExtract)
        {
            if (_tools.PasswordRequired) _passwordBox?.Focus();
            else if (_access is not null) Report?.Invoke("当前 PDF 权限禁止搜索和提取文本。");
            return;
        }
        _tools.OrganizationVisible = false;
        DismissNavigation();
        DismissSignatures();
        DismissAnnotations();
        DismissForms();
        DismissContentEdit();
        DismissOcr();
        DismissRedaction();
        DismissTextRecovery();
        _tools.SearchVisible = true;
        _searchBox?.Focus();
        _searchBox?.SelectAll();
    }

    private async Task FindAsync()
    {
        if (_model is not { } model || _pdf is null || _access is not { Info.MayExtract: true } access ||
            string.IsNullOrWhiteSpace(_tools.Query))
            return;
        using var request = _search.Begin();
        if (request is null) return;
        _tools.SearchStatus = "正在查找…";
        string query = _tools.Query;
        try
        {
            var results = await access.SearchTextAsync(query, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _tools.ClearSearchResults();
                var matches = new List<(int Page, ReaderHit Result)>();
                int count = results.Hits.Sum(hit => hit.Count);
                foreach (var hit in results.Hits)
                {
                    foreach (var occurrence in hit.Occurrences)
                    {
                        matches.Add((hit.PageNumber, new ReaderHit(
                            $"第 {hit.PageNumber} 页 · {occurrence.Number}/{hit.Count}", occurrence.Preview, _tools.SelectResult,
                            () =>
                            {
                                if (ReferenceEquals(_model, model)) LocateFindMatch(hit.PageNumber, occurrence.Bounds);
                            })));
                    }
                }
                foreach (var page in _ocrPages.Values)
                {
                    if (!results.PagesWithoutText.Contains(page.PageNumber)) continue;
                    var lines = page.FindLines(query);
                    if (lines.IsEmpty) continue;
                    var line = page.Lines[lines[0]];
                    count += lines.Length;
                    matches.Add((page.PageNumber,
                        new ReaderHit($"第 {page.PageNumber} 页 · {lines.Length} 个识别行", line.Text, _tools.SelectResult, () =>
                        {
                            ClearFindCue();
                            if (ReferenceEquals(_model, model)) LocateOcrSearchMatch(page.PageNumber, line.Bounds);
                        })));
                }
                foreach (var match in matches.OrderBy(match => match.Page)) _tools.Hits.Add(match.Result);
                _tools.SearchStatus = count > 0 ? $"{count} 处命中 · {matches.Select(match => match.Page).Distinct().Count()} 页"
                    : results.PagesWithText == 0 ? "此文件没有原生文字层。可先识别扫描文字。" : "没有匹配项。";
                if (results.PagesWithText > 0 && !results.PagesWithoutText.IsEmpty)
                    _tools.SearchStatus += $" · {results.PagesWithoutText.Length} 页无原生文字";
                if (results.OccurrencesLimited) _tools.SearchStatus += $" · 可逐处定位 {_tools.Hits.Count} 项";
                if (_tools.Hits.Count > 0) _tools.SelectResult(_tools.Hits[0]);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _tools.SearchStatus = "无法提取文本。";
                Report?.Invoke(error.Message);
            }).ConfigureAwait(false);
        }
    }

    private async Task CopyPageAsync()
    {
        if (_pdf is null || _access is not { Info.MayExtract: true } access)
            return;
        using var request = _copy.Begin();
        if (request is null) return;
        int page = CurrentPageNumber;
        try
        {
            var text = await access.ReadPageTextAsync(page, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                bool fromOcr = false;
                if (string.IsNullOrWhiteSpace(text) && _ocrPages.TryGetValue(page, out var scanned))
                {
                    text = string.Join(Environment.NewLine, scanned.Lines.Select(line => line.Text));
                    fromOcr = true;
                }
                if (string.IsNullOrWhiteSpace(text))
                    Report?.Invoke("此页面没有可复制的文字。可先识别扫描文字。");
                else
                {
                    Clipboard.SetText(text);
                    Report?.Invoke(fromOcr ? "已复制当前页识别文字。" : "已复制当前页文本。");
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () => Report?.Invoke(error.Message)).ConfigureAwait(false);
        }
    }

    private void PageKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _pageBox is null)
            return;
        if (int.TryParse(_pageBox.Text, out int page) && page >= 1 && page <= DisplayPageCount)
            Navigate(page - 1);
        else
        {
            Report?.Invoke("页码超出文档范围。");
            NotifyPage();
        }
        e.Handled = true;
    }

    private void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        _ = FindAsync();
        e.Handled = true;
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _opening.Dispose();
        _render.Dispose();
        _search.Dispose();
        _copy.Dispose();
        _readTextPage.Dispose();
        DetachTextSelection();
        PreviewKeyDown -= StepFindShortcut;
        _fitTimer.Stop();
        _fitTimer.Tick -= OnFitTimer;
        _navigationWork.Dispose();
        _pageLinkWork.Dispose();
        _signatureWork.Dispose();
        DismissAnnotations();
        _annotationRead.Dispose();
        _annotationSave.Dispose();
        DismissForms();
        _formRead.Dispose();
        _formWrite.Dispose();
        DetachContentEdit();
        _contentRead.Dispose();
        _contentWrite.Dispose();
        if (_pageBox is not null) _pageBox.KeyDown -= PageKey;
        if (_searchBox is not null) _searchBox.KeyDown -= SearchKey;
        _pageBox = null;
        _searchBox = null;
        DetachAccess();
        DetachForms();
        DetachOcr();
        _ocrRead.Dispose();
        _ocrWrite.Dispose();
        DetachRedaction();
        _redaction.Dispose();
        _textRecoveryWork.Dispose();
        DetachAnnotations();
        DetachPageLinks();
        DetachNavigation();
        DetachSignatures();
        BindViewScroll(null);
        DetachOrganizer();
        ResetDocument();
        base.Dispose();
    }

    private sealed record PrintedPages(int Count, Func<int, double, CancellationToken, Task<FixedPdfFrame>> Render,
        Action<int>? PageChanged);

    private sealed partial class ReaderTools : Bindable
    {
        private readonly PdfReader _owner;
        private string _page = "1", _count = "/  0", _message = "", _query = "", _status = "";
        private ImageSource? _image;
        private double _width = 600, _height = 850;
        private bool _visible;
        private bool _organizationAvailable, _organizationVisible, _navigationVisible, _signaturesVisible;

        internal ReaderTools(PdfReader owner)
        {
            _owner = owner;
            ManualZoomCommand = new(() => owner.ZoomMode = PdfZoomMode.Manual);
            FitWidthCommand = new(() => owner.ZoomMode = PdfZoomMode.FitWidth);
            FitPageCommand = new(() => owner.ZoomMode = PdfZoomMode.FitPage);
            PreviousCommand = new(() => owner.Navigate(owner._page - 1), () => owner._page > 0);
            NextCommand = new(() => owner.Navigate(owner._page + 1), () => owner._page + 1 < owner.DisplayPageCount);
            SearchCommand = new(() => _ = owner.FindAsync(), () => owner._pdf is not null && owner.MayExtract);
            CopyCommand = new(() => _ = owner.CopyPageAsync(), () => owner._pdf is not null && owner.MayExtract);
            DismissCommand = new(() => SearchVisible = false);
            OrganizeCommand = new(() =>
            {
                SearchVisible = false;
                owner.DismissNavigation();
                owner.DismissSignatures();
                owner.DismissAnnotations();
                owner.DismissForms();
                owner.DismissContentEdit();
                owner.DismissOcr();
                owner.DismissRedaction();
                owner.DismissTextRecovery();
                OrganizationVisible = !_organizationVisible;
            }, () => owner._pdf is not null);
            NavigationCommand = new(owner.ToggleNavigation, () => owner._pdf is not null && !owner.IsProtected && owner._navigationPane is not null);
            SignaturesCommand = new(owner.ToggleSignatures, () => owner._pdf is not null && !owner.IsProtected && owner._signaturePane is not null);
            AnnotationCommand = new(owner.ToggleAnnotations, () => owner._pdf is not null && !owner.IsProtected && owner._annotationPane is not null);
            FormCommand = new(owner.ToggleForms, () => owner._pdf is not null && !owner.IsProtected && owner._formPane is not null);
            ContentEditCommand = new(owner.ToggleContentEdit, () => owner._pdf is not null && !owner.IsProtected && owner._contentPane is not null);
            OcrCommand = new(owner.ToggleOcr, () => OperatingSystem.IsWindows() && owner._pdf is not null && owner.MayExtract && owner._ocrPane is not null);
            RedactionCommand = new(owner.ToggleRedaction, () => owner.MayRedact);
            UnlockCommand = new(owner.Unlock, () => CanUnlock);
            LockCommand = new(owner.LockPdf, () => owner._access?.Info.IsEncrypted == true);
            PreviousFindCommand = new(() => StepFind(-1), () => Hits.Count > 1);
            NextFindCommand = new(() => StepFind(1), () => Hits.Count > 1);
            TextRecoveryCommand = new(owner.ToggleTextRecovery, () => owner.IsTextRecoveryEnabled && owner._pdf is not null && owner.MayExtract);
            CloseTextRecoveryCommand = new(owner.DismissTextRecovery);
            PreviewTextRecoveryCommand = new(() => _ = owner.PreviewTextRecoveryAsync(), () => !_textRecoveryBusy);
            ChooseTextRecoveryPathCommand = new(owner.ChooseTextRecoveryPath, () => CanSaveTextRecovery);
            SaveTextRecoveryCommand = new(() => _ = owner.SaveTextRecoveryAsync(), () => CanSaveTextRecovery);
        }
        public WorksCommand PreviousCommand { get; }
        public WorksCommand NextCommand { get; }
        public WorksCommand SearchCommand { get; }
        public WorksCommand CopyCommand { get; }
        public WorksCommand DismissCommand { get; }
        public WorksCommand OrganizeCommand { get; }
        public WorksCommand NavigationCommand { get; }
        public WorksCommand SignaturesCommand { get; }
        public ObservableCollection<ReaderHit> Hits { get; } = [];
        public string PageNumber { get => _page; set => Set(ref _page, value); }
        public string PageCount { get => _count; set => Set(ref _count, value); }
        public ImageSource? PageImage
        {
            get => _image;
            set { if (Set(ref _image, value)) Notify(nameof(PaperVisibility)); }
        }
        public Visibility PaperVisibility => UiState.Visible(PageImage is not null);
        public double PageWidth { get => _width; set { if (Set(ref _width, value)) PageGeometryChanged(); } }
        public double PageHeight { get => _height; set { if (Set(ref _height, value)) PageGeometryChanged(); } }
        private void PageGeometryChanged()
        {
            AnnotationCueChanged();
            RedactionBoxesChanged();
            NotifySearchGeometry();
            NotifyTextSelectionGeometry();
        }
        public string Message
        {
            get => _message;
            set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }
        public Visibility MessageVisibility => UiState.Visible(_message.Length > 0);
        public bool SearchVisible
        {
            set
            {
                if (!Set(ref _visible, value)) return;
                if (!value)
                {
                    _owner._search.Cancel();
                    SearchStatus = "";
                    ClearSearchResults();
                }
                Notify(nameof(SearchVisibility));
            }
        }
        public Visibility SearchVisibility => UiState.Visible(_visible);
        internal bool OrganizationAvailable { set { if (Set(ref _organizationAvailable, value)) Notify(nameof(OrganizerButtonVisibility)); } }
        public bool OrganizationVisible { get => _organizationVisible; set { if (Set(ref _organizationVisible, value)) Notify(nameof(OrganizerVisibility)); } }
        public Visibility OrganizerButtonVisibility => UiState.Visible(_organizationAvailable);
        public Visibility OrganizerVisibility => UiState.Visible(_organizationVisible);
        public Visibility NavigationButtonVisibility => UiState.Visible(_owner._navigationPane is not null);
        public Visibility NavigationVisibility => UiState.Visible(_navigationVisible);
        public bool NavigationVisible
        {
            get => _navigationVisible;
            set { if (Set(ref _navigationVisible, value)) Notify(nameof(NavigationVisibility)); }
        }
        internal void NavigationPartChanged()
        {
            Notify(nameof(NavigationButtonVisibility));
            NavigationCommand.Requery();
        }
        public Visibility SignatureButtonVisibility => UiState.Visible(_owner._signaturePane is not null);
        public Visibility SignatureVisibility => UiState.Visible(_signaturesVisible);
        public bool SignaturesVisible
        {
            get => _signaturesVisible;
            set { if (Set(ref _signaturesVisible, value)) Notify(nameof(SignatureVisibility)); }
        }
        internal void SignaturePartChanged()
        {
            Notify(nameof(SignatureButtonVisibility));
            SignaturesCommand.Requery();
        }
        public string Query
        {
            get => _query;
            set
            {
                if (Set(ref _query, value))
                {
                    _owner._search.Cancel();
                    ClearSearchResults();
                    SearchStatus = "";
                }
            }
        }
        public string SearchStatus { get => _status; set => Set(ref _status, value); }
        internal void Requery()
        {
            PreviousCommand.Requery();
            NextCommand.Requery();
            SearchCommand.Requery();
            CopyCommand.Requery();
            OrganizeCommand.Requery();
            NavigationCommand.Requery();
            SignaturesCommand.Requery();
            AnnotationCommand.Requery();
            FormCommand.Requery();
            ContentEditCommand.Requery();
            OcrCommand.Requery();
            RedactionCommand.Requery();
            TextRecoveryCommand.Requery();
        }
    }

    private sealed class ReaderHit : Bindable
    {
        private bool _current;
        public string Page { get; }
        public string Preview { get; }
        public WorksCommand OpenCommand { get; }
        public bool IsCurrent { get => _current; set => Set(ref _current, value); }
        internal Action Navigate { get; }

        internal ReaderHit(string page, string preview, Action<ReaderHit> select, Action navigate)
        {
            Page = page;
            Preview = preview;
            Navigate = navigate;
            OpenCommand = new(() => select(this));
        }
    }

}

public sealed class PrintPreviewControl : ContentControl
{
    public static readonly DependencyProperty LayoutSettingsProperty = DependencyProperty.Register(nameof(LayoutSettings),
        typeof(FrameworkElement), typeof(PrintPreviewControl), new PropertyMetadata(null));

    static PrintPreviewControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PrintPreviewControl), new FrameworkPropertyMetadata(typeof(PrintPreviewControl)));

    public FrameworkElement? LayoutSettings
    {
        get => (FrameworkElement?)GetValue(LayoutSettingsProperty);
        set => SetValue(LayoutSettingsProperty, value);
    }
}
