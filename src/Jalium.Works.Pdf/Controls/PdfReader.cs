using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Documents;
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
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FindCue))]
    public PdfReader() : base(DocumentKind.Pdf)
    {
        _tools = new ReaderTools(this);
        TemplateState = _tools;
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
        DetachRedaction();
        DetachAnnotations();
        DetachPageLinks();
        DetachNavigation();
        DetachSignatures();
        base.OnApplyTemplate();
        if (_disposed) return;
        _pageBox = GetTemplateChild("PART_PdfPage") as TextBox;
        _searchBox = GetTemplateChild("PART_PdfSearch") as TextBox;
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
        _opening.Cancel();
        _render.Cancel();
        _search.Cancel();
        _copy.Cancel();
        DismissAnnotations();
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
        _model = null;
        _page = 0;
        ReplaceBitmap(null);
        _tools.Message = "";
        _tools.ClearSearchResults();
        _tools.SearchStatus = "";
        NotifyPage();
        UpdateOrganizer();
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
            authorized = await PdfReadAccess.OpenAsync(model.Bytes, password, request.Token, Session?.Snapshot.Revision ?? 0).ConfigureAwait(false);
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
                _ = RenderAsync(PageForView(_pdf.PageCount));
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

    private async Task RenderAsync(int page)
    {
        if (_pdf is not { } pdf || page < 0 || page >= pdf.PageCount)
            return;
        using var request = _render.Begin();
        if (request is null) return;
        double zoom = Zoom;
        if (_page != page)
        {
            CancelReviewPlacement();
            SetAnnotationCue(null);
            _copy.Cancel();
            ResetPageLinks();
            ReplaceBitmap(null);
            _organizer?.SetActivePage(page + 1);
        }
        _page = page;
        NotifyPage();
        _tools.Message = "正在渲染页面…";
        try
        {
            var frame = await pdf.RenderPreviewAsync(page, zoom, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                var image = BitmapImage.FromDecodedImage(frame.Image);
                _tools.PageWidth = frame.DisplaySize.Width;
                _tools.PageHeight = frame.DisplaySize.Height;
                ReplaceBitmap(image);
                _tools.Message = "";
                ApplyPendingDestination();
                ApplyRestoredView();
                LoadPageLinks();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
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
        _tools.PageLinksChanged();
        previous?.Dispose();
    }

    private void Navigate(int next)
    {
        if (_pdf is null || next == _page || next < 0 || next >= _pdf.PageCount)
            return;
        _pendingDestination = null;
        _restoredView = null;
        _scroll?.ScrollToVerticalOffset(0);
        _ = RenderAsync(next);
    }

    private void NotifyPage()
    {
        _tools.PageNumber = (_page + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _tools.PageCount = $"/  {_pdf?.PageCount ?? 0}";
        SetStatus(_pdf is { } pdf ? $"第 {_page + 1} / {pdf.PageCount} 页" : "");
        _navigationPane?.SetActivePage(_page + 1);
        RefreshAnnotations();
        RefreshOcr();
        RefreshRedaction();
        RefreshContentEdit();
        _tools.NotifySearchGeometry();
        _tools.Requery();
        if (_pdf is not null) ReviewPageChanged?.Invoke(_page + 1);
    }

    protected override void OnZoomChanged() { if (_pdf is { } pdf) _ = RenderAsync(PageForView(pdf.PageCount)); }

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
        if (int.TryParse(_pageBox.Text, out int page) && page >= 1 && page <= _pdf?.PageCount)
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

    internal void Print(string title)
    {
        if (_pdf is not { } input)
            return;
        if (_access?.Info.MayPrint != true)
        {
            Report?.Invoke("当前 PDF 权限禁止打印。");
            return;
        }
        try
        {
            var dialog = new PrintDialog { MinPage = 1, MaxPage = (uint)input.PageCount, PageRange = new PageRange(1, input.PageCount) };
            if (dialog.ShowDialog() != true || !ReferenceEquals(input, _pdf))
                return;
            using var print = input.Retain();
            using var output = new PdfPrintPages(input, new Size(dialog.PrintableAreaWidth, dialog.PrintableAreaHeight));
            dialog.PrintDocument(output, title);
        }
        catch (Exception error) { Report?.Invoke(error.Message); }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _opening.Dispose();
        _render.Dispose();
        _search.Dispose();
        _copy.Dispose();
        PreviewKeyDown -= StepFindShortcut;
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
            PreviousCommand = new(() => owner.Navigate(owner._page - 1), () => owner._page > 0);
            NextCommand = new(() => owner.Navigate(owner._page + 1), () => owner._pdf is { } pdf && owner._page + 1 < pdf.PageCount);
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
        public ImageSource? PageImage { get => _image; set => Set(ref _image, value); }
        public double PageWidth { get => _width; set { if (Set(ref _width, value)) PageGeometryChanged(); } }
        public double PageHeight { get => _height; set { if (Set(ref _height, value)) PageGeometryChanged(); } }
        private void PageGeometryChanged()
        {
            AnnotationCueChanged();
            RedactionBoxesChanged();
            NotifySearchGeometry();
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
        internal bool OrganizationVisible { set { if (Set(ref _organizationVisible, value)) Notify(nameof(OrganizerVisibility)); } }
        public Visibility OrganizerButtonVisibility => UiState.Visible(_organizationAvailable);
        public Visibility OrganizerVisibility => UiState.Visible(_organizationVisible);
        public Visibility NavigationButtonVisibility => UiState.Visible(_owner._navigationPane is not null);
        public Visibility NavigationVisibility => UiState.Visible(_navigationVisible);
        internal bool NavigationVisible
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
        internal bool SignaturesVisible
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

    private sealed class PdfPrintPages(FixedPdfPages input, Size size) : DocumentPaginator, IDocumentPaginatorSource, IDisposable
    {
        private BitmapImage? _current;
        public override bool IsPageCountValid => true;
        public override int PageCount => input.PageCount;
        public override Size PageSize { get; set; } = size;
        public override IDocumentPaginatorSource Source => this;
        public DocumentPaginator DocumentPaginator => this;

        public override DocumentPage GetPage(int pageNumber)
        {
            if (pageNumber < 0 || pageNumber >= PageCount)
                return DocumentPage.Missing;
            var frame = input.RenderPrintAsync(pageNumber, PageSize).GetAwaiter().GetResult();
            var size = frame.DisplaySize;
            var rect = new Rect((PageSize.Width - size.Width) / 2, (PageSize.Height - size.Height) / 2, size.Width, size.Height);
            _current?.Dispose();
            _current = BitmapImage.FromDecodedImage(frame.Image);
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
                context.DrawImage(_current, rect);
            return new DocumentPage(drawing, PageSize, new Rect(new Point(0, 0), PageSize), rect);
        }

        public void Dispose() => _current?.Dispose();
    }
}

public sealed class PrintPreviewControl : ContentControl
{
    static PrintPreviewControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PrintPreviewControl), new FrameworkPropertyMetadata(typeof(PrintPreviewControl)));
}

internal sealed class PdfPreviewWindow : Window
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PreviewActions))]
    public PdfPreviewWindow(Window owner, string title, byte[] document, Action<string> notify,
        Func<Window, int, CancellationToken, Task>? savePng = null,
        Func<Window, CancellationToken, Task>? savePdf = null, string? outputDetails = null)
    {
        Owner = owner;
        Title = title + " · 打印预览";
        TitleBarStyle = WindowTitleBarStyle.Native;
        Width = 950;
        Height = 830;
        MinWidth = 640;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var reader = new PdfReader { IsPageOrganizationEnabled = false, Report = notify,
            Session = DocumentSession.FromDocument(new ModelPdf(Guid.NewGuid(), ImmutableArray.Create(document))) };
        if (outputDetails is not null)
            reader.SetResourceReference(StyleProperty, "Works.PdfPrintPage");
        var actions = new PreviewActions(title, outputDetails, reader, Close, notify,
            savePng is null ? null : (page, token) => savePng(this, page, token),
            savePdf is null ? null : (_, token) => savePdf(this, token));
        Content = new PrintPreviewControl { Content = reader, DataContext = actions };
        Closed += (_, _) =>
        {
            actions.Dispose();
            reader.Dispose();
        };
    }

    private sealed class PreviewActions : IDisposable
    {
        private readonly PdfReader _reader;
        private readonly Action<string> _notify;
        private readonly LatestUiRequest _export = new();
        private bool _saving;
        private bool _closed;

        public PreviewActions(string title, string? outputDetails, PdfReader reader, Action close, Action<string> notify,
            Func<int, CancellationToken, Task>? savePng, Func<int, CancellationToken, Task>? savePdf)
        {
            _reader = reader;
            _notify = notify;
            Title = title;
            OutputDetails = outputDetails;
            PrintCommand = new(() => reader.Print(title));
            CloseCommand = new(close);
            SavePngVisibility = savePng is null ? Visibility.Collapsed : Visibility.Visible;
            SavePdfVisibility = savePdf is null ? Visibility.Collapsed : Visibility.Visible;
            SavePngCommand = new(() => BeginSave(savePng), () => !_saving && !_closed && savePng is not null);
            SavePdfCommand = new(() => BeginSave(savePdf), () => !_saving && !_closed && savePdf is not null);
        }

        private void BeginSave(Func<int, CancellationToken, Task>? save)
        {
            if (_saving || _closed || save is null) return;
            int page = _reader.CurrentPageNumber;
            _saving = true;
            RefreshCommands();
            _reader.Dispatcher.BeginInvoke(() => _ = SaveAsync(save, page));
        }

        private async Task SaveAsync(Func<int, CancellationToken, Task> save, int page)
        {
            using var request = _export.Begin();
            if (request is null) return;
            try { await save(page, request.Token); }
            catch (Exception error)
            {
                if (request.IsCurrent) _notify(error.Message);
            }
            finally
            {
                _saving = false;
                if (!_closed) RefreshCommands();
            }
        }

        private void RefreshCommands()
        {
            SavePngCommand.Requery();
            SavePdfCommand.Requery();
        }

        public void Dispose()
        {
            _closed = true;
            _export.Dispose();
        }

        public string Title { get; }
        public string? OutputDetails { get; }
        public Visibility OutputDetailsVisibility => OutputDetails is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility SavePngVisibility { get; }
        public Visibility SavePdfVisibility { get; }
        public WorksCommand PrintCommand { get; }
        public WorksCommand CloseCommand { get; }
        public WorksCommand SavePngCommand { get; }
        public WorksCommand SavePdfCommand { get; }
    }

}
