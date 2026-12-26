using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.PowerPoint;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public class EditorFrame : ContentControl
{
    static EditorFrame() => DefaultStyleKeyProperty.OverrideMetadata(typeof(EditorFrame), new FrameworkPropertyMetadata(typeof(EditorFrame)));

    internal void RefreshTransferredVisuals() => InvalidateSubtree(this);

    private static void InvalidateSubtree(DependencyObject? visual)
    {
        if (visual is null) return;
        if (visual is UIElement element)
            element.InvalidateVisual();
        int count = VisualTreeHelper.GetChildrenCount(visual);
        for (int index = 0; index < count; index++)
            InvalidateSubtree(VisualTreeHelper.GetChild(visual, index));
    }
}

internal sealed partial class DocumentTab : Bindable, IDisposable
{
    private WorkspaceModel _workspace;
    private bool _current;
    private bool _leading;
    private bool _dragging;
    private bool _reviewVisible;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DocumentTab))]
    internal DocumentTab(WorkspaceModel workspace, WorkspaceDocument document, Guid? workbookWindowId = null)
    {
        _workspace = workspace;
        Document = document;
        WorkbookWindowId = workbookWindowId;
        Kind = Session.Snapshot.Document.Kind;
        PresentationPages = Kind == DocumentKind.Presentation ? new() : null;
        Editor = Kind switch
        {
            DocumentKind.Text => new WordEditor(),
            DocumentKind.Workbook => new ExcelEditor(),
            DocumentKind.Presentation => new PowerPointEditor(),
            DocumentKind.Pdf => new PdfReader(),
            _ => throw new ArgumentOutOfRangeException()
        };
        Editor.Report = workspace.Inform;
        if (Editor is PowerPointEditor slides)
            slides.SelectFinalCopyAsync = request => _workspace.SelectFinalCopyAsync(this, request);
        if (Editor is ExcelEditor excel) excel.WorkbookWindowId = workbookWindowId;
        Editor.Session = Session;
        if (Editor is ExcelEditor spreadsheet) spreadsheet.SetCustomFunctions(WorkbookTextFunctions);
        if (Editor is WordEditor word)
        {
            workspace.BindProofingDictionary(word);
            word.PersonalProofingWordAdded += OnProofingWordAdded;
            word.DisplayedZoomChanged += OnZoomChanged;
            word.FileLinkRequested += OpenWordFileLink;
            word.ReviewOpenRequested += OpenWordReview;
            word.MailingOpenRequested += OpenWordMailing;
        }
        if (Editor is PdfReader reader)
        {
            reader.DisplayedZoomChanged += OnZoomChanged;
            reader.PageCopySaved += OpenPdfCopy;
            reader.TextCopySaved += OpenPdfCopy;
            reader.ExternalLinkRequested += OpenPdfLink;
        }
        Frame = new EditorFrame { Content = Editor, DataContext = this };
        if (document.SharedStorage is not null || document.SharedPreview is not null)
        {
            Presence = new DocumentPresenceWorkspace(this);
            PresencePane = new PresencePane { DataContext = Presence };
        }
        TogglePresence = new(() =>
        {
            CloseExtension();
            CloseCompatibility();
            _presenceVisible = !_presenceVisible;
            if (_presenceVisible) _reviewVisible = false;
            NotifySidebars();
        }, () => Presence is not null);
        if (document.SharedReview is { } review)
        {
            ReviewPane = new SharedReviewPane { DataContext = review };
            if (Editor is PdfReader preview) review.AttachPdf(preview);
            _reviewVisible = true;
        }
        ToggleReview = new(() =>
        {
            CloseExtension();
            CloseCompatibility();
            _reviewVisible = !_reviewVisible;
            if (_reviewVisible) _presenceVisible = false;
            NotifySidebars();
        }, () => ReviewPane is not null);

        NormalizeTextWidth = new(() => _ = _workspace.Run(PreviewWidthAsync), () => !Busy && !Session.IsReadOnly && Kind != DocumentKind.Pdf);
        HomeCommand = new(() => _workspace.GoHome());
        ReadingFullScreenCommand = new(() => _workspace.Window.ToggleReadingFullScreen());
        SelectCommand = new(() => _workspace.SelectTab(this));
        CloseCommand = new(() => _ = _workspace.Run(() => _workspace.CloseTabAsync(this)), () => !Busy);
        SaveCommand = new(() => _ = _workspace.Run(() => _workspace.SaveAsync(this)),
            () => !Busy && (Document.SharedStorage?.CanAct(Session) ?? true));
        SaveAsCommand = new(() => _ = _workspace.Run(() => _workspace.SaveAsync(this, true)), () => !Busy);
        SavePasswordCommand = new(() => _ = _workspace.Run(() => _workspace.SaveAsync(this, setPassword: true)),
            () => Kind != DocumentKind.Pdf && Document.SharedStorage is null && Document.OfflineStorage is null && !Busy);
        UndoCommand = new(Undo, () => Session.CanUndo && !Busy);
        RedoCommand = new(Redo, () => Session.CanRedo && !Busy);
        FindCommand = new(Editor.Find);
        ExportCommand = new(() => _ = _workspace.Run(() => _workspace.ExportAsync(this)), () => !Busy);
        ValidatePdfCommand = new(() => _ = _workspace.Run(() => _workspace.ValidatePdfAsync(this)), () => !Busy);
        PreviewCommand = new(() => _ = _workspace.Run(() => _workspace.PreviewAsync(this)), () => !Busy);
        NoticesCommand = new(ToggleCompatibility, () => !Busy && !Session.Notices.IsDefaultOrEmpty);
        FileSourceCommand = new(() => _ = _workspace.Run(() => _workspace.ShowFileSourceAsync(this)), () => !Busy);
        ZoomOutCommand = new(() => ChangeZoom(-0.1), () => DisplayedZoom > 0.5);
        ZoomInCommand = new(() => ChangeZoom(0.1), () => DisplayedZoom < 2.0);
        ZoomResetCommand = new(() => SetManualZoom(1));
        NewWorkbookWindowCommand = new(() => _ = _workspace.Run(() => _workspace.NewWorkbookWindowAsync(this)),
            () => Kind == DocumentKind.Workbook && !Busy && Session.GetWorkbookWindows().Length < WorkbookWindowViews.MaximumWindows);
        LinkWorkbookScrollCommand = new(Document.ToggleScrollLink, () => !Busy && Document.Views.Skip(1).Any());
        Session.Changed += OnSessionChanged;
        Editor.StatusChanged += OnViewState;
        Editor.ZoomChanged += OnZoomChanged;
        Document.Attach(this);
    }

    internal WorkspaceDocument Document { get; }
    public DocumentSession Session => Document.Session;
    internal WorkspaceModel Workspace => _workspace;
    private Guid? WorkbookWindowId { get; }
    internal Guid? ScopedWorkbookWindowId => Session.Snapshot.Document is WorkbookDocument book && book.PrimaryWindowId == WorkbookWindowId
        ? null : WorkbookWindowId;
    public DocumentKind Kind { get; }
    internal DocumentOutput.PresentationPageCache? PresentationPages { get; }
    internal (PresentationPrintOptions Options, double Dpi)? PresentationPrint { get; set; }
    public DocumentPane Editor { get; }
    public EditorFrame Frame { get; }
    public SharedReviewPane? ReviewPane { get; }
    public PresencePane? PresencePane { get; }
    public DocumentPresenceWorkspace? Presence { get; }
    public WorksCommand TogglePresence { get; }
    public Visibility PresenceVisibility => WorkspaceModel.Visible(_presenceVisible);
    public Visibility PresenceActionVisibility => WorkspaceModel.Visible(PresencePane is not null);
    public bool PresenceIsOpen => _presenceVisible;
    private bool _presenceVisible;

    private void NotifySidebars()
    {
        Notify(nameof(ReviewVisibility));
        Notify(nameof(ReviewIsOpen));
        Notify(nameof(PresenceVisibility));
        Notify(nameof(PresenceIsOpen));
    }
    public WorksCommand ToggleReview { get; }
    public bool ReviewIsOpen => _reviewVisible;
    public Visibility ReviewVisibility => WorkspaceModel.Visible(_reviewVisible);
    public Visibility ReviewActionVisibility => WorkspaceModel.Visible(ReviewPane is not null);
    public string Title => Document.Title;
    public string ViewTitle => Document.ViewTitle(this);
    public bool IsLeading { get => _leading; internal set => Set(ref _leading, value); }
    public bool IsDragging { get => _dragging; internal set => Set(ref _dragging, value); }
    public bool IsUncreated => !Session.IsReadOnly && Session.Path is null && Document.SharedStorage is null && Document.OfflineStorage is null;
    public bool IsModifiedFile => !Session.IsReadOnly && (Document.SharedStorage?.HasChanges(Session) ??
        ((Session.Path is not null || Document.OfflineStorage is not null) && Session.IsDirty));
    public bool HasPendingStorage => IsUncreated || IsModifiedFile;
    public string TabName => $"{ViewTitle}，{(IsUncreated ? "首次保存前" : IsModifiedFile ? "有未保存的修改" :
        Document.OfflineStorage?.Label ?? (Session.IsReadOnly ? "只读" : "已保存"))}";
    public string CloseTabName => $"关闭 {ViewTitle}";
    public string KindLabel => FileAppearance.KindLabel(Kind);
    public string Icon => FileAppearance.Icon(Kind);
    public Jalium.UI.Media.Brush Accent => FileAppearance.Brush(Kind, false);
    public Jalium.UI.Media.Brush Tint => FileAppearance.Brush(Kind, true);
    internal void RefreshAppearance()
    {
        Notify(nameof(Accent));
        Notify(nameof(Tint));
    }

    public string FileStatus => Document.SharedStorage is { } shared
        ? shared.Status(Session)
        : Busy ? "正在处理…"
        : (Document.LocalSaveFailed ? "保存失败" : Document.OfflineStorage?.Label ?? (Session.IsReadOnly ? "只读" : IsUncreated ? "尚未首次保存" :
        Session.IsDirty ? "有未保存的修改" : "已保存到此设备")) + (Session.IsPasswordProtected ? " · 有打开密码" : "");
    public string DocumentStatus
    {
        get
        {
            var format = Session.SourceInfo.Format;
            return format is { } actual ? $"{FileSourceLabels.OriginLabel(Document)} · {FileSourceLabels.Format(actual)} · {FileStatus}" :
                FileStatus;
        }
    }
    public string PasswordActionLabel => Session.IsPasswordProtected ? "更改打开密码" : "设置打开密码";
    public Visibility PasswordActionVisibility => WorkspaceModel.Visible(Kind != DocumentKind.Pdf && Document.SharedStorage is null && Document.OfflineStorage is null);
    public string SaveLabel => Document.SharedStorage is { } shared ? !shared.IsConnected ? "重新连接" :
        shared.SaveLocally ? "保存草稿" : "提交修订"
        : Document.OfflineStorage is not null ? "保存到此设备" : Session.IsReadOnly ? "保存副本" : "保存";
    public string SaveHint => $"{SaveLabel}（Ctrl+S）";
    public bool StorageNeedsAttention => Document.SharedStorage?.NeedsAttention ?? Document.LocalSaveFailed;
    public string PageStatus => Editor.ViewStatus;
    public string SelectionSummary => Editor.ViewSelectionSummary;
    public string SelectionDetails => Editor.ViewSelectionDetails;
    public Visibility SelectionSummaryVisibility => WorkspaceModel.Visible(SelectionSummary.Length != 0);
    private double DisplayedZoom => Editor switch
    {
        WordEditor word => word.DisplayedZoom,
        PdfReader pdf => pdf.DisplayedZoom,
        _ => Editor.Zoom
    };
    public string ZoomLabel => $"{DisplayedZoom:P0}";
    public Visibility EditingVisibility => WorkspaceModel.Visible(!Session.IsReadOnly);
    public Visibility ExportVisibility => WorkspaceModel.Visible(Kind != DocumentKind.Pdf);
    public Visibility PdfValidationVisibility => WorkspaceModel.Visible(Kind == DocumentKind.Pdf);
    public Visibility NoticeVisibility => WorkspaceModel.Visible(!Session.Notices.IsDefaultOrEmpty);
    public string NoticeHeading => $"兼容性提示 · {Session.Notices.Length}";
    public bool IsCurrent
    {
        get => _current;
        set { if (Set(ref _current, value)) Notify(nameof(CurrentTabMark)); }
    }
    public bool IsReadingView => Editor.IsReadingView;

    internal void SetReadingView(bool reading)
    {
        if (IsReadingView == reading) return;
        Editor.IsReadingView = reading;
        if (reading) CloseCompatibility();
        Notify(nameof(IsReadingView));
    }
    public bool Busy
    {
        get => Document.Busy;
        set => Document.Busy = value;
    }

    public WorksCommand HomeCommand { get; }
    public WorksCommand ReadingFullScreenCommand { get; }
    public WorksCommand SelectCommand { get; }
    public WorksCommand CloseCommand { get; }
    public WorksCommand SaveCommand { get; }
    public WorksCommand SaveAsCommand { get; }
    public WorksCommand SavePasswordCommand { get; }
    public WorksCommand UndoCommand { get; }
    public WorksCommand RedoCommand { get; }
    public WorksCommand FindCommand { get; }
    public WorksCommand ExportCommand { get; }
    public WorksCommand ValidatePdfCommand { get; }
    public WorksCommand PreviewCommand { get; }
    public WorksCommand NoticesCommand { get; }
    public WorksCommand FileSourceCommand { get; }
    public WorksCommand ZoomOutCommand { get; }
    public WorksCommand ZoomInCommand { get; }
    public WorksCommand ZoomResetCommand { get; }
    internal WorksCommand NewWorkbookWindowCommand { get; }
    internal WorksCommand LinkWorkbookScrollCommand { get; }

    internal void TransferTo(WorkspaceModel workspace)
    {
        _workspace = workspace;
        Editor.Report = workspace.Inform;
    }

    internal void RefreshViewTitle()
    {
        _workspace.Window.WorkspaceView?.PrepareForTitleChange();
        Notify(nameof(Title));
        Notify(nameof(ViewTitle));
        Notify(nameof(CloseTabName));
        NotifyStorageState();
        _workspace.RefreshWindowTitle();
    }

    internal void RefreshBusy()
    {
        Notify(nameof(Busy));
        Notify(nameof(FileStatus)); Notify(nameof(DocumentStatus));
        RefreshTabDescription();
        Notify(nameof(StorageNeedsAttention));
        Requery();
        RequeryWorkbookWindows();
        _workspace.DetachTabCommand.Requery();
        _workspace.SaveTemplateCommand.Requery();
    }

    internal void RequeryWorkbookWindows()
    {
        if (Kind != DocumentKind.Workbook) return;
        NewWorkbookWindowCommand.Requery();
        LinkWorkbookScrollCommand.Requery();
    }

    private void OnSessionChanged(object? sender, DocumentSnapshot eventArgs)
    {
        if (eventArgs.Document is PresentationDocument deck) PresentationPages?.InvalidateChanged(deck);
        if (Frame.Dispatcher.CheckAccess()) Apply();
        else _ = Frame.Dispatcher.BeginInvoke(Apply);

        void Apply()
        {
            if (ExtensionPane?.Preview is { } preview && eventArgs.Revision > preview.Revision)
                ExtensionPane.InvalidatePreview("文档已更新，请关闭后重新预览。");
            Presence?.RefreshSurface();
            _compatibilityReview?.Refresh();
            RefreshStorageState();
        }
    }

    internal void RefreshStorageState()
    {
        NotifyStorageState();
        Notify(nameof(SaveLabel));
        Notify(nameof(SaveHint));
        Notify(nameof(StorageNeedsAttention));
        Presence?.NotifySynchronizationState();
        Requery();
    }

    private void NotifyStorageState()
    {
        Notify(nameof(FileStatus)); Notify(nameof(DocumentStatus)); Notify(nameof(TabName));
        RefreshTabDescription();
        Notify(nameof(PasswordActionLabel));
        Notify(nameof(IsUncreated)); Notify(nameof(IsModifiedFile)); Notify(nameof(HasPendingStorage));
    }

    private void OnViewState(object? sender, EventArgs e)
    {
        Notify(nameof(PageStatus));
        Notify(nameof(SelectionSummary));
        Notify(nameof(SelectionDetails));
        Notify(nameof(SelectionSummaryVisibility));
    }
    private void OnProofingWordAdded(object? sender, TextProofingTerm term) => _workspace.AddPersonalProofingWord(sender, term);
    private void OpenPdfCopy(object? sender, string path) => _ = _workspace.Run(() => _workspace.OpenPathAsync(path));

    private void OpenPdfLink(object? sender, Uri address) => _ = _workspace.Run(() => _workspace.OpenPdfLinkAsync(this, address));
    private void OpenWordFileLink(object? sender, TextFileLinkTarget target) => _ = _workspace.Run(() => _workspace.OpenWordFileLinkAsync(target));
    private void OpenWordReview(object? sender, WordReviewOpenEventArgs args) => _workspace.OpenWordReviewVersions(args);
    private void OpenWordMailing(object? sender, WordMailingOpenEventArgs args) => Workspace.OpenWordMailing(args);

    private void OnZoomChanged(object? sender, EventArgs e)
    {
        Notify(nameof(ZoomLabel));
        ZoomInCommand.Requery();
        ZoomOutCommand.Requery();
    }

    private void ChangeZoom(double delta) => SetManualZoom(Math.Round(DisplayedZoom + delta, 2));

    private void SetManualZoom(double zoom)
    {
        Editor.Zoom = zoom;
        if (Editor is WordEditor { PageViewVisibility: Visibility.Visible } word)
            word.FitPageWidth = false;
        else if (Editor is PdfReader pdf)
            pdf.ZoomMode = PdfZoomMode.Manual;
    }

    internal void Undo()
    {
        if (!Busy && Document.TryCommitInput() && Session.CanUndo && !Session.Undo())
            Workspace.Inform("此操作涉及另一份工作簿。请保持两份工作簿打开，并先撤销另一份工作簿中较新的修改。");
    }

    internal void Redo()
    {
        if (!Busy && Document.TryCommitInput() && Session.CanRedo && !Session.Redo())
            Workspace.Inform("此操作涉及另一份工作簿。请保持两份工作簿打开，并先完成另一份工作簿中更早的重做。");
    }

    private void Requery()
    {
        NormalizeTextWidth.Requery();
        FileSourceCommand.Requery();
        NoticesCommand.Requery();
        _compatibilityReview?.Requery();
        CloseCommand.Requery(); SaveCommand.Requery(); SaveAsCommand.Requery(); SavePasswordCommand.Requery(); UndoCommand.Requery();
        RedoCommand.Requery(); ExportCommand.Requery(); ValidatePdfCommand.Requery(); PreviewCommand.Requery();
    }

    public void Dispose()
    {
        CloseCompatibility();
        CloseExtension();
        _extensionRequest.Dispose();
        Document.Release(this, Presence?.CloseAsync() ?? Task.CompletedTask);
        Session.Changed -= OnSessionChanged;
        Editor.StatusChanged -= OnViewState;
        Editor.ZoomChanged -= OnZoomChanged;
        if (Editor is WordEditor word)
        {
            word.PersonalProofingWordAdded -= OnProofingWordAdded;
            word.DisplayedZoomChanged -= OnZoomChanged;
            word.FileLinkRequested -= OpenWordFileLink;
            word.ReviewOpenRequested -= OpenWordReview;
            word.MailingOpenRequested -= OpenWordMailing;
        }
        if (Editor is PdfReader reader)
        {
            reader.DisplayedZoomChanged -= OnZoomChanged;
            reader.PageCopySaved -= OpenPdfCopy;
            reader.TextCopySaved -= OpenPdfCopy;
            reader.ExternalLinkRequested -= OpenPdfLink;
        }
        if (Editor is PowerPointEditor slides) slides.SelectFinalCopyAsync = null;
        Editor.Dispose();
        if (PresentationPages is { } pages)
            _ = pages.DisposeAsync();
    }
}
