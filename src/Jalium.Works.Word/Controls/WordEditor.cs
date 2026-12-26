using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Styling;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

[TemplatePart(Name = "PART_CellEditorLayer", Type = typeof(Canvas))]
[TemplatePart(Name = "PART_CellEditor", Type = typeof(WordTextCanvas))]
[TemplatePart(Name = "PART_ParagraphRuler", Type = typeof(WordParagraphRuler))]
[TemplatePart(Name = "PART_SearchPane", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_SearchText", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_SearchResults", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_PageHeaderText", Type = typeof(RichTextBox))]
[TemplatePart(Name = "PART_PageFooterText", Type = typeof(RichTextBox))]
[TemplatePart(Name = "PART_EditRestrictionPassword", Type = typeof(PasswordBox))]
[TemplatePart(Name = "PART_EditRestrictionConfirmation", Type = typeof(PasswordBox))]
[TemplatePart(Name = "PART_EditRestrictionUnlock", Type = typeof(PasswordBox))]
public partial class WordEditor : DocumentPane
{
    private const double DipsPerPoint = 96.0 / 72.0;
    private static readonly DependencyProperty RunSnapToGridProperty = DependencyProperty.RegisterAttached(
        "RunSnapToGrid", typeof(bool?), typeof(WordEditor), new PropertyMetadata(null));
    private readonly ConditionalWeakTable<Paragraph, ParagraphInfo> _paragraphMap = new();
    private readonly TextTools _tools;
    private RichTextBox? _editor;
    private WordPageView? _pageView;
    private Border? _paper;
    private WordTables? _tables;
    private TextBox? _searchBox;
    private TextDocument? _displayed;
    private bool _projecting;
    private bool _applyingEdit;
    private Guid _typingGroup;
    private long _lastTypingTime;

    static WordEditor() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordEditor), new FrameworkPropertyMetadata(typeof(WordEditor)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TextTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(HeaderFooterTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NavigationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NavigationRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PictureTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FigureTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FigureRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(EquationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ContentControlTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProtectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MailMergeTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MailingTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MailingField))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SearchTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SearchRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DocumentFontTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(StatisticsTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(StatisticsMetric))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SpeechTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WaveBar))]
    public WordEditor() : base(DocumentKind.Text)
    {
        _tools = new TextTools(this);
        Unloaded += StopSpeechOnUnload;
        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) _tools.ArrangeRibbon(ActualWidth);
            if (_tools.Speech.IsOpen && GetTemplateChild("PART_SpeechText") is TextBox { IsKeyboardFocused: true })
                _tools.Speech.RevealText();
        };
        TemplateState = _tools;
    }

    public static readonly DependencyProperty PaperWidthProperty = DependencyProperty.Register(nameof(PaperWidth), typeof(double),
        typeof(WordEditor), new PropertyMetadata(794d));
    public static readonly DependencyProperty PaperHeightProperty = DependencyProperty.Register(nameof(PaperHeight), typeof(double),
        typeof(WordEditor), new PropertyMetadata(1123d));
    public static readonly DependencyProperty PaperPaddingProperty = DependencyProperty.Register(nameof(PaperPadding), typeof(Thickness),
        typeof(WordEditor), new PropertyMetadata(new Thickness(75.6)));
    public static readonly DependencyProperty PageViewVisibilityProperty = DependencyProperty.Register(nameof(PageViewVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));
    /// <summary>Identifies the preference for sizing fixed pages to the reading viewport.</summary>
    public static readonly DependencyProperty FitPageWidthProperty = DependencyProperty.Register(nameof(FitPageWidth), typeof(bool),
        typeof(WordEditor), new PropertyMetadata(false, OnFitPageWidthChanged));

    /// <summary>Gets or sets whether fixed pages follow the available width. Zoom retains the manual level.</summary>
    public bool FitPageWidth { get => (bool)GetValue(FitPageWidthProperty)!; set => SetValue(FitPageWidthProperty, value); }

    /// <summary>The magnification currently displayed, including viewport-based zoom in fixed-page view.</summary>
    public double DisplayedZoom => IsPageViewOpen ? _pageView?.DisplayedZoom ?? Zoom : Zoom;

    /// <summary>Raised when the displayed magnification changes.</summary>
    public event EventHandler? DisplayedZoomChanged;
    private double _lastDisplayedZoom = 1;

    public double PaperWidth { get => (double)GetValue(PaperWidthProperty)!; private set => SetValue(PaperWidthProperty, value); }
    public double PaperHeight { get => (double)GetValue(PaperHeightProperty)!; private set => SetValue(PaperHeightProperty, value); }
    public Thickness PaperPadding { get => (Thickness)GetValue(PaperPaddingProperty)!; private set => SetValue(PaperPaddingProperty, value); }
    public Visibility PageViewVisibility { get => (Visibility)GetValue(PageViewVisibilityProperty)!; private set => SetValue(PageViewVisibilityProperty, value); }
    private bool IsPageViewOpen => PageViewVisibility == Visibility.Visible;

    internal (WordPagePreview Preview, int PageNumber)? GetOpenPagePreview(DocumentSnapshot snapshot) =>
        IsPageViewOpen && !_showingMergePreview && _pageView?.GetPreparedPreview(snapshot) is { } preview
            ? (preview, _pageView.CurrentPageNumber) : null;

    public override void OnApplyTemplate()
    {
        _tools.Protection.BindPasswords(null, null, null);
        UnbindInlineCellEditor();
        UnbindBodyComposition();
        var previousPageView = _pageView;
        if (previousPageView is not null)
        {
            previousPageView.Dismissed -= DismissPageView;
            previousPageView.PagePointPressed -= FigurePagePoint;
            previousPageView.EditingHost = null;
        }
        if (_editor is not null)
        {
            if (_editor is WordTextCanvas previousCanvas)
            {
                previousCanvas.SetPictureAssets(null);
                previousCanvas.SetInlineTableDocument(null);
                previousCanvas.TableParagraphId = null;
                previousCanvas.InlineTablePressed = null;
                previousCanvas.InlineTableError = null;
                previousCanvas.InlineTableLayoutChanged -= InlineTableLayoutChanged;
            }
            _editor.TextChanged -= Edited;
            _editor.SelectionChanged -= BodySelectionChanged;
            _editor.PreviewKeyDown -= HandleFormatShortcut;
            _editor.PreviewTextInput -= GuardListInput;
            _editor.PreviewMouseDoubleClick -= OpenPictureMarker;
            _editor.DragOver -= PictureDragOver;
            _editor.Drop -= PictureDrop;
        }
        base.OnApplyTemplate();
        _tools.Protection.BindPasswords(GetTemplateChild("PART_EditRestrictionPassword") as PasswordBox,
            GetTemplateChild("PART_EditRestrictionConfirmation") as PasswordBox, GetTemplateChild("PART_EditRestrictionUnlock") as PasswordBox);
        _tools.PageBands.BindEditors(GetTemplateChild("PART_PageHeaderText") as RichTextBox,
            GetTemplateChild("PART_PageFooterText") as RichTextBox);
        _statisticsPane = GetTemplateChild("PART_StatisticsPane") as FrameworkElement;
        BindOutline();
        BindComments();
        BindProofing();
        BindChartData();
        BindRevisions();
        BindVersionReview();
        BindDecorations();
        BindNotes();
        BindReferences();
        BindStyleInspector();
        BindParagraphRuler();
        _editor = GetTemplateChild("PART_Text") as RichTextBox;
        _pageView = GetTemplateChild("PART_PageView") as WordPageView;
        _paper = GetTemplateChild("PART_Paper") as Border;
        BindSearch();
        _tables = GetTemplateChild("PART_Tables") as WordTables;
        _displayed = null;
        if (!ReferenceEquals(previousPageView, _pageView))
        {
            previousPageView?.Dispose();
            _showingMergePreview = false;
        }
        if (_pageView is not null)
        {
            _pageView.EditingHost = this;
            _pageView.RefreshReadingTheme();
            _pageView.Dismissed += DismissPageView;
            _pageView.PagePointPressed += FigurePagePoint;
        }
        else SetPageViewOpen(false);
        if (_editor is not null)
        {
            if (_editor is WordTextCanvas canvas)
            {
                canvas.TableParagraphId = paragraph => _paragraphMap.TryGetValue(paragraph, out var info) ? info.Id : null;
                canvas.InlineTablePressed = InlineTablePressed;
                canvas.InlineTableError = message => Report?.Invoke(message);
                canvas.InlineTableLayoutChanged += InlineTableLayoutChanged;
            }
            _editor.TextChanged += Edited;
            _editor.SelectionChanged += BodySelectionChanged;
            _editor.PreviewKeyDown += HandleFormatShortcut;
            _editor.PreviewTextInput += GuardListInput;
            _editor.PreviewMouseDoubleClick += OpenPictureMarker;
            _editor.DragOver += PictureDragOver;
            _editor.Drop += PictureDrop;
            SetPictureClipboardMenu(_editor);
            _editor.IsUndoEnabled = false;
        }
        BindBodyComposition();
        BindInlineCellEditor();
        BindViewScroll(GetTemplateChild("PART_TextScroll") as ScrollViewer);
        OnZoomChanged();
        if (Session is { } session) Refresh(session.Snapshot);
        if (_pendingBookmark is { } bookmark && _editor is not null)
        {
            _pendingBookmark = null;
            NavigateToBookmark(bookmark);
        }
        _tools.Refresh();
        QueueRestoredView();
    }

    protected override void SessionChanged()
    {
        _restoredView = null;
        _pendingBookmark = null;
        _tools.Speech.Reset();
        _tools.Search.Close(restoreFocus: false);
        _tools.Statistics.Reset();
        _tools.Fonts.Close();
        _tools.PageBands.ChangeSession();
        SwitchInlineCellSession();
        CloseComments();
        CloseProofing();
        CloseRevisions();
        CloseDecorations();
        CloseNotes();
        CloseReferences();
        CloseStyleInspector();
        CancelFieldCommand();
        CloseOutline();
        _tools.ContentControls.Close();
        _tools.Protection.Close();
        _tools.MailMerge.ChangeSession();
        _tools.Mailing.ChangeSession();
        _tools.Figures.Reset();
        ResetChapters();
        ClosePageView(restoreFocus: false);
        if (Session is null) ClearDocumentView();
        else if (_editor is WordTextCanvas canvas) canvas.SetInlineTableDocument(null);
        _tools.Refresh();
    }

    private void ClearDocumentView()
    {
        _displayed = null;
        _paragraphMap.Clear();
        _typingGroup = Guid.Empty;
        _tools.TablesVisible = false;
        _tables?.ClearDocument();
        _tools.Navigation.ClearDocument();
        _tools.Sections.ClearDocument();
        _tools.Pictures.ClearDocument();
        SetStatus("");
        SetSelectionSummary("");
        if (_editor is not { } editor) return;

        bool projecting = _projecting;
        _projecting = true;
        try
        {
            if (editor is WordTextCanvas canvas)
            {
                canvas.ClearParagraphTabs();
                canvas.SetInlineTableDocument(null);
                canvas.SetPictureAssets(null);
                canvas.SetEquationPresence(false);
                canvas.SetControlPresence(false);
            }
            editor.IsReadOnly = true;
            editor.Document = new FlowDocument();
        }
        finally { _projecting = projecting; }
    }

    protected override void Refresh(DocumentSnapshot snapshot)
    {
        if (snapshot.Document is not TextDocument document) return;
        RefreshDocument(snapshot, document);
        StatisticsSelectionChanged();
    }

    private void RefreshDocument(DocumentSnapshot snapshot, TextDocument document)
    {
        _tools.Search.Refresh(snapshot.Revision);
        _tools.Fonts.Refresh(snapshot);
        RefreshChapterState(document);
        UpdateOutline(snapshot);
        RefreshComments(document);
        RefreshProofing(snapshot);
        RefreshRevisions(document);
        RefreshDecorations(document);
        RefreshNotes(document);
        RefreshReferences(document);
        if (IsPageViewOpen && !_showingMergePreview) _pageView?.SetSnapshot(snapshot);
        RefreshPaperBackground(document.PageBackgroundColor);
        var page = document.GetFirstPageGeometry();
        PaperWidth = page.Width * DipsPerPoint;
        PaperHeight = page.Height * DipsPerPoint;
        PaperPadding = new Thickness(page.Left * DipsPerPoint, page.Top * DipsPerPoint,
            page.Right * DipsPerPoint, page.Bottom * DipsPerPoint);
        _tools.SetPage(document.Page);
        _tools.Sections.Refresh(document);
        _tools.Equations.Refresh(document);
        _tools.ContentControls.Refresh(document);
        _tools.Protection.Refresh(document);
        _tools.MailMerge.Refresh(document);
        _tools.PageBands.Refresh(document);
        _tools.Navigation.Refresh(document);
        _tools.Pictures.Refresh(document);
        _tools.Figures.Refresh(snapshot);
        RefreshStyleInspector(document);
        _tables?.Update(this, document);
        if (_editor is not null and not WordTextCanvas && _displayed is null && document.Tables.Length != 0 &&
            !_tools.PageBands.IsOpen && ReferencesVisibility != Visibility.Visible)
            _tools.TablesVisible = true;
        string details = (!document.Tables.IsEmpty ? $"  ·  {document.Tables.Length:N0} 个表格" : "") +
            (!document.SectionBreaks.IsEmpty ? $"  ·  {document.SectionBreaks.Length + 1:N0} 节" : "");
        _tools.Statistics.RefreshSummary(snapshot, document, details);
        if (_editor is null || IsPageViewOpen)
            return;
        _editor.IsReadOnly = Session?.IsReadOnly != false || document.EditingProtection is { IsActive: true } protection &&
            (protection.Mode is TextEditingMode.FillForms or TextEditingMode.Comments or TextEditingMode.Unsupported ||
                protection.Mode == TextEditingMode.ReadOnly && !document.EditableRanges.Any(range => range.GrantsEveryone));
        var canvas = _editor as WordTextCanvas;
        canvas?.SetMinimumDocumentHeight(_paper is null ? 0 : Math.Max(0,
            PaperHeight - PaperPadding.Top - PaperPadding.Bottom - _paper.BorderThickness.Top - _paper.BorderThickness.Bottom));
        canvas?.SetPictureAssets(document.Assets, document.Assets.IsEmpty && HasUncachedPictures(document.Paragraphs));
        if (_displayed?.Paragraphs != document.Paragraphs)
        {
            canvas?.SetEquationPresence(document.Paragraphs.Any(paragraph => paragraph.Runs.Any(run => run.Equation is not null)));
            canvas?.SetControlPresence(document.Paragraphs.Any(paragraph => paragraph.Runs.Any(run => run.ContentControl is not null)));
        }
        if (_displayed is { } current && current.Paragraphs == document.Paragraphs && current.Tables == document.Tables &&
            current.Page == document.Page && current.Lists == document.Lists && current.ListStyles == document.ListStyles &&
            current.NumberingStyles == document.NumberingStyles &&
            current.Styles == document.Styles && current.DefaultTabWidth == document.DefaultTabWidth &&
            current.Proofing?.DefaultLanguage == document.Proofing?.DefaultLanguage &&
            current.IgnoreHangingIndentForNumberingTab == document.IgnoreHangingIndentForNumberingTab || _applyingEdit)
        {
            _displayed = document;
            canvas?.SetInlineTableDocument(document);
            return;
        }
        _typingGroup = Guid.Empty;
        var offset = _editor.CaretPosition?.DocumentOffset ?? 0;
        var caret = CaptureTextPosition(_editor.CaretPosition);
        var selectionStart = CaptureTextPosition(_editor.Selection.Start);
        var selectionEnd = CaptureTextPosition(_editor.Selection.End);
        bool wasSelected = !_editor.Selection.IsEmpty;
        if (Session?.IsSharedMerge(snapshot.Revision) == true && _displayed is { } before)
        {
            caret = MapSharedTextPosition(caret, before, document, stickToFollowingText: true);
            selectionStart = MapSharedTextPosition(selectionStart, before, document, stickToFollowingText: true);
            selectionEnd = MapSharedTextPosition(selectionEnd, before, document, stickToFollowingText: false);
        }
        _projecting = true;
        try
        {
            var flow = new FlowDocument
            {
                FontFamily = new FontFamily("Segoe UI"), Foreground = UiState.Brush("#1B2921"), FontSize = 11.5 * DipsPerPoint, PagePadding = new Thickness(0)
            };
            var markers = TextNumbering.Resolve(document);
            var styles = new TextStyleResolver(document.Styles);
            var projected = new Dictionary<Guid, Paragraph>();
            canvas?.ClearParagraphTabs();
            foreach (var model in document.Paragraphs)
            {
                if (_chapterOwners.ContainsKey(model.Id)) continue;
                var style = styles.ForParagraph(model);
                var marker = markers.GetValueOrDefault(model.Id);
                var alignment = TextStyleResolver.Alignment(model, style, marker);
                var para = new Paragraph { TextAlignment = ToAlignment(alignment) };
                var layout = TextStyleResolver.Layout(model, style, marker);
                ApplyRole(para, model.Role, marker, style, layout, document.DefaultTabWidth);
                _paragraphMap.Add(para, new ParagraphInfo(model.Id, model.Role, model.Numbering, marker)
                {
                    ProjectedAlignment = alignment
                });
                PresentParagraph(para, model, styles, style with { Bold = Equals(para.FontWeight, FontWeights.Bold) });
                if (marker is not null && (marker.Text.Length > 0 || marker.PictureBullet is not null))
                    ProjectListMarker(para, marker, layout, document, canvas);
                canvas?.RegisterParagraphTabs(para, layout, model, document);
                flow.Blocks.Add(para);
                projected.Add(model.Id, para);
            }
            _editor.Document = flow;
            canvas?.InvalidatePictures();
            var fallback = flow.ContentStart.GetPositionAtOffset(offset) ?? flow.ContentEnd;
            if (offset == 0 && projected.GetValueOrDefault(document.Paragraphs[0].Id) is { } initial &&
                ListPrefixLength(initial) > 0)
                fallback = GetBodyPosition(initial, 0) ?? fallback;
            var currentPosition = RestoreTextPosition(caret, projected) ?? fallback;
            _editor.CaretPosition = currentPosition;
            if (wasSelected && RestoreTextPosition(selectionStart, projected) is { } first && RestoreTextPosition(selectionEnd, projected) is { } last)
                _editor.Selection.Select(first, last);
            else
                _editor.Selection.Select(currentPosition, currentPosition);
            _displayed = document;
            canvas?.SetInlineTableDocument(document);
        }
        finally { _projecting = false; }
        _tools.Sections.RefreshPagination();
        _tools.Sections.RefreshParagraphLayout();
    }

    protected override void OnZoomChanged()
    {
        if (_paper is not null)
            _paper.LayoutTransform = Zoom == 1 ? null : new ScaleTransform(Zoom, Zoom);
        _pageView?.SetScale(Zoom, FitPageWidth);
        NotifyDisplayedZoom();
    }

    private static void OnFitPageWidthChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var editor = (WordEditor)sender;
        editor._pageView?.SetScale(editor.Zoom, (bool)args.NewValue!);
        editor.NotifyDisplayedZoom();
    }

    internal void NotifyDisplayedZoom()
    {
        double zoom = DisplayedZoom;
        if (_lastDisplayedZoom == zoom) return;
        _lastDisplayedZoom = zoom;
        DisplayedZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    public override void Activate()
    {
        if (_tools.Speech.IsOpen) { _tools.Speech.Focus(); return; }
        if (IsPageViewOpen) _pageView?.ActivatePage();
        else if (_inlineCellDraft is not null) _inlineCellEditor?.Focus();
        else if (!_tools.Search.IsOpen)
            _editor?.Focus();
        QueueRestoredView();
    }

    public override void Find() => OpenSearch(replace: false);

    /// <summary>Opens the Word find-and-replace pane in the current editing or page view.</summary>
    public void FindAndReplace() => OpenSearch(replace: true);

    private void OpenSearch(bool replace)
    {
        if (Session?.Snapshot is not { Document: TextDocument document } snapshot || _searchPane is null) return;
        var selection = IsPageViewOpen ? null : CaptureSearchSelection(document);
        var pageSelection = IsPageViewOpen && !_showingMergePreview ? _pageView?.CurrentTextSelection(snapshot) : null;
        if (!TryCommitPendingInput() || Session?.Snapshot is not { } current) return;
        if (_showingMergePreview) ClosePageView(restoreFocus: false);
        CloseOutline();
        _tools.Search.Open(selection, pageSelection, current.Revision, replace);
        _searchBox?.Focus();
        _searchBox?.SelectAll();
    }

    public override void CommitPendingInput() => TryCommitPendingInput();

    public override bool TryCommitPendingInput() => _tools.Speech.AllowCommit() && CommitWordInput();

    private bool CommitWordInput()
    {
        if (HasInputComposition)
        {
            Report?.Invoke("请先确认或取消当前的输入法选词。");
            return false;
        }
        if (!TryCommitInlineCell()) return false;
        _tables?.Commit();
        return _tools.PageBands.Commit() && _tools.Pictures.Commit();
    }

    private void OpenPageView() => ShowPageView(focus: true);

    private bool ShowPageView(bool focus)
    {
        if (_pageView is not { } pageView || Session is not { } session || IsPageViewOpen || !TryCommitPendingInput()) return false;
        CloseProofing();
        SetPageViewOpen(true);
        pageView.SetSnapshot(session.Snapshot);
        if (focus) pageView.Focus();
        _tools.Refresh();
        return true;
    }

    private void DismissPageView(object? sender, EventArgs args)
    {
        if (!_showingMergePreview && Session?.Snapshot is { Document: TextDocument document } snapshot &&
            _pageView?.TextSelection(snapshot) is { } selection)
        {
            ClosePageView(restoreFocus: false);
            if (RestorePageTextSelection(document, selection.Start, selection.End, selection.Focus, selection.Paragraphs)) return;
            Activate();
        }
        else ClosePageView();
    }

    private void ClosePageView(bool restoreFocus = true)
    {
        if (!IsPageViewOpen) return;
        SetPageViewOpen(false);
        _showingMergePreview = false;
        _pageView?.SetSnapshot(null);
        if (Session?.Snapshot is { Document: TextDocument current } snapshot && !ReferenceEquals(_displayed, current))
            Refresh(snapshot);
        _tools.Refresh();
        if (restoreFocus)
        {
            if (_tools.Search.IsOpen) _searchBox?.Focus();
            else Activate();
        }
    }

    private void SetPageViewOpen(bool open)
    {
        if (IsPageViewOpen == open) return;
        PageViewVisibility = UiState.Visible(open);
        if (Session?.Snapshot.Document is TextDocument document)
        {
            RefreshComments(document);
            RefreshRevisions(document);
            RefreshDecorations(document);
            RefreshNotes(document);
            RefreshReferences(document);
        }
        _tools.RefreshMode();
        UpdateChapterAvailability();
        NotifyDisplayedZoom();
    }

    private void InsertTable()
    {
        if (!TryCommitPendingInput()) return;
        if (!CanEdit || Session?.Snapshot.Document is not TextDocument doc)
            return;
        var p = _editor?.Selection.Start.Paragraph;
        Guid? anchor = p is not null && _paragraphMap.TryGetValue(p, out var identity) ? identity.Id : doc.Paragraphs[^1].Id;
        if (anchor is { } id && !doc.Paragraphs.Any(para => para.Id == id))
            anchor = doc.Paragraphs[^1].Id;
        var page = doc.GetSectionLayouts()[CaretSectionIndex(doc)].ResolvePage();
        double width = (page.Width - page.Left - page.Right) / 3;
        var table = new TextTable(Guid.NewGuid(), anchor, [width, width, width],
            [TextTableRow.Create(3) with { Header = true }, TextTableRow.Create(3), TextTableRow.Create(3)]);
        if (Execute(new ReplaceParagraphs(doc.Paragraphs, doc.Tables.Add(table))))
        {
            _tools.TablesVisible = true;
            _tables?.Select(table.Id);
        }
    }

    internal bool ChangeTables(ImmutableArray<TextTable> tables, TextTableColumnChange? columnChange = null)
        => Session?.Snapshot.Document is TextDocument doc && Execute(new ReplaceParagraphs(doc.Paragraphs, tables,
            RevisionAuthor: CurrentRevisionAuthor, RevisionTime: DateTimeOffset.UtcNow) { TableColumnChange = columnChange });

    internal bool ApplyTableStylePreset(Guid tableId, WordTableStylePreset preset)
    {
        if (!TryCommitPendingInput() || Session?.Snapshot.Document is not TextDocument document ||
            document.Tables.FirstOrDefault(table => table.Id == tableId) is not { } table) return false;
        return Execute(WordTableStyling.ApplyPreset(document, table, preset, CurrentRevisionAuthor));
    }

    private bool OpenInlineTableCell(WordInlineTableCell cell)
    {
        if (_tables is not { } tables || IsPageViewOpen || _tools.PageBands.IsOpen && !_tools.PageBands.Close()) return false;
        _tools.TablesVisible = true;
        return _tools.TablesVisible && tables.FocusInlineCell(cell);
    }

    internal void TrackInlineTableSelection(Guid table, CellAddress address)
    {
        if (_tools.TablesVisible && _editor is WordTextCanvas canvas)
            canvas.SetInlineTableSelection((table, address));
    }

    private void HandleFormatShortcut(object sender, KeyEventArgs e)
    {
        if (_bodyComposition?.IsComposing == true)
        {
            if (e.Key == Key.Escape)
            {
                _bodyComposition.Cancel();
                e.Handled = true;
            }
            return;
        }
        if (HandleSelectedCellKey(e)) return;
        if (e.Key == Key.Enter && CanEdit && Keyboard.Modifiers is ModifierKeys.Control or (ModifierKeys.Control | ModifierKeys.Shift))
        {
            InsertBreakAtCaret(Keyboard.Modifiers == ModifierKeys.Control ? TextParagraphPagination.PageBreak : TextColumnLayout.Break);
            e.Handled = true;
            return;
        }
        RememberRevisionDelete(e);
        if (HandleEquationClipboard(e))
        {
            e.Handled = true;
            return;
        }
        if (HandlePictureClipboard(e))
            return;
        if (HandleNumberingShortcut(e))
            return;
        if (HandleTrackedParagraphKey(e)) return;
        KeepMarkerOnParagraphSplit(e);
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return;
        switch (e.Key)
        {
            case Key.B: Format("Bold"); break;
            case Key.I: Format("Italic"); break;
            case Key.U: Format("Underline"); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Edited(object sender, TextChangedEventArgs e)
    {
        if (_projecting || _applyingEdit || !CanEdit ||
            _editor is WordTextCanvas canvas && (canvas.UpdatingInlineTableSpacing || canvas.UpdatingTabSpacing))
            return;
        string? group = null;
        if (_bodyComposition?.IsComposing == true || _bodyImeCommitPending)
            _typingGroup = Guid.Empty;
        else
        {
            long now = Environment.TickCount64;
            if (_typingGroup == Guid.Empty || now - _lastTypingTime > 850)
                _typingGroup = Guid.NewGuid();
            _lastTypingTime = now;
            group = _typingGroup.ToString("N");
        }
        var hint = _revisionInput;
        _revisionInput = null;
        Transfer(group, hint);
    }

    private bool CanEdit => Session is { IsReadOnly: false } && _editor is not null && !IsPageViewOpen;

    private void Transfer(string? group = null, RevisionInput? hint = null)
    {
        if (!CanEdit || _editor is null || Session?.Snapshot.Document is not TextDocument original)
            return;
        var oldChapterOwners = _chapterOwners;
        var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
        var continuation = _pendingListSplit;
        _pendingListSplit = null;
        Dictionary<Guid, TextParagraph>? originalById = null;
        bool refreshMarkers = false;
        foreach (var paragraph in _editor.Document.Blocks.OfType<Paragraph>())
        {
            if (!_paragraphMap.TryGetValue(paragraph, out var model))
            {
                var next = continuation is { } split && paragraphs.Count > 0 && paragraphs[^1].Id == split.After ? split.Next : null;
                model = new ParagraphInfo(Guid.NewGuid(), ParagraphRole.Body, next);
                _paragraphMap.Add(paragraph, model);
            }
            var runs = ReadInlines(paragraph.Inlines).ToImmutableArray();
            if (runs.IsEmpty)
                runs = [new TextRun("")];
            var sameSlot = paragraphs.Count < original.Paragraphs.Length ? original.Paragraphs[paragraphs.Count] : null;
            var previous = sameSlot?.Id == model.Id ? sameSlot : (originalById ??= original.Paragraphs.ToDictionary(item => item.Id)).GetValueOrDefault(model.Id);
            var currentAlignment = FromAlignment(paragraph.TextAlignment);
            bool alignmentEdited = model.AlignmentEdited || model.ProjectedAlignment != currentAlignment;
            var alignment = !alignmentEdited && previous is not null ? previous.Alignment : currentAlignment;
            bool explicitlyLeft = alignmentEdited ? alignment == ParagraphAlignment.Left &&
                (original.Styles is not null || paragraph.FlowDirection == FlowDirection.RightToLeft) : previous?.ExplicitAlignment == true;
            model.ProjectedAlignment = currentAlignment;
            model.AlignmentEdited = false;
            paragraphs.Add(previous is not null && previous.Role == model.Role && previous.Alignment == alignment &&
                previous.ExplicitAlignment == explicitlyLeft && previous.Numbering == model.Numbering
                && previous.Runs.SequenceEqual(runs) ? previous :
                new TextParagraph(model.Id, runs, model.Role, alignment)
                {
                    Numbering = model.Numbering, SuppressStyleNumbering = previous?.SuppressStyleNumbering == true,
                    Typography = previous?.Typography, Pagination = previous?.Pagination, Layout = previous?.Layout,
                    Proofing = previous?.Proofing,
                    NativeParagraphId = previous?.NativeParagraphId,
                    StyleId = previous?.Role == model.Role ? previous.StyleId : null,
                    ExplicitAlignment = explicitlyLeft,
                    SuppressLineNumbering = previous?.SuppressLineNumbering == true,
                    OutlineLevel = previous?.Role == model.Role ? previous.OutlineLevel : null
                });
            bool hasMarker = model.Marker is { Text.Length: > 0 } or { PictureBullet: not null };
            refreshMarkers |= hasMarker != (ListPrefixLength(paragraph) != 0) ||
                model.Marker is not null && previous is not null && model.Role != previous.Role;
            refreshMarkers |= _editor is WordTextCanvas textCanvas && textCanvas.NeedsTabProjection(paragraph);
            refreshMarkers |= LeafInlines(paragraph.Inlines).OfType<Run>().Any(run => ProjectedEquation(run) is not null || ProjectedContentControl(run) is not null
                ? run.Text.Length != 1 || run.Text[0] != TextEquation.Anchor : ProjectedPicture(run) is { } picture
                ? run.Text.Length != 1 || run.Text[0] != PictureReplacement ||
                    _editor is WordTextCanvas canvas && canvas.HasPictureAsset(picture.AssetId)
                : !IsLiteralPictureCharacter(run) && run.Text.Contains(PictureReplacement));
        }
        if (paragraphs.Count == 0)
            return;
        _applyingEdit = true;
        try
        {
            var visible = paragraphs.ToImmutable();
            var projected = WordChapterFolds.Restore(original.Paragraphs, visible, oldChapterOwners);
            bool sequenceChanged = !original.Lists.IsEmpty &&
                !original.Paragraphs.Select(item => item.Id).SequenceEqual(projected.Select(item => item.Id));
            var now = DateTimeOffset.UtcNow;
            DocumentEdit edit = ExactRevisionInput(original, projected, hint, now) ?? new ReplaceParagraphs(projected, UseSuppliedPictures: true,
                RevisionAuthor: CurrentRevisionAuthor, RevisionTime: now);
            var changed = Execute(edit, group);
            bool projectionChanged = changed && Session.Snapshot.Document is TextDocument refreshed &&
                refreshed.Paragraphs.Zip(projected).Any(pair => pair.First.Numbering != pair.Second.Numbering ||
                    TextHeadingReferences.HasLiveField(pair.First) && pair.First.Text != pair.Second.Text);
            bool foldChanged = (oldChapterOwners.Count != 0 || _chapterOwners.Count != 0) &&
                (UnfoldForVisibleParagraphs(visible.Select(paragraph => paragraph.Id)) ||
                    oldChapterOwners.Count != _chapterOwners.Count || oldChapterOwners.Keys.Any(id => !_chapterOwners.ContainsKey(id)));
            if (foldChanged || (changed ? sequenceChanged || refreshMarkers || projectionChanged
                : refreshMarkers || Session.Snapshot.Document is TextDocument current && !current.Paragraphs.SequenceEqual(projected)))
            {
                _displayed = null;
                if (foldChanged) _outlineSnapshot = null;
                _applyingEdit = false;
                Refresh(Session.Snapshot);
            }
        }
        finally { _applyingEdit = false; }
    }

    private static IEnumerable<TextRun> ReadInlines(IEnumerable<Inline> inlines)
    {
        HashSet<Guid>? pictures = null;
        HashSet<Guid>? equations = null;
        HashSet<Guid>? controls = null;
        return Read(inlines);

        IEnumerable<TextRun> Read(IEnumerable<Inline> input)
        {
            foreach (var inline in input)
            {
                if (inline is Span span)
                {
                    var children = Read(span.Inlines);
                    if (span.GetValue(TabGroupProperty) is true)
                        children = TextNavigation.JoinPlainRuns([.. children]);
                    foreach (var nested in children)
                        yield return nested;
                }
                else if (inline is LineBreak line)
                    yield return new TextRun(line.GetValue(FlowBreakMarkerProperty) is char marker ? marker.ToString() : "\n");
                else if (inline is InlineUIContainer)
                {
                    if (ProjectedContentControl(inline) is { } control)
                    {
                        if ((controls ??= []).Add(control.Id)) yield return TextRun.FromContentControl(control);
                    }
                    else if (ProjectedPicture(inline) is { } picture && (pictures ??= []).Add(picture.Id))
                        yield return TextRun.FromPicture(picture);
                }
                else if (inline is Run run)
                {
                    string content = run.Text;
                    if (MarkerText(run) is { } prefix)
                    {
                        int index = content.IndexOf(prefix, StringComparison.Ordinal);
                        if (index < 0)
                            continue;
                        content = content.Remove(index, prefix.Length);
                    }

                    if (ProjectedContentControl(run) is { } control)
                    {
                        int marker = content.IndexOf(TextContentControl.Anchor);
                        if (marker >= 0 && (controls ??= []).Add(control.Id))
                        {
                            if (StripPictureCharacters(content[..marker]) is { Length: > 0 } before) yield return new TextRun(before);
                            yield return TextRun.FromContentControl(control);
                            if (StripPictureCharacters(content[(marker + 1)..]) is { Length: > 0 } after) yield return new TextRun(after);
                        }
                        else if (StripPictureCharacters(content) is { Length: > 0 } plain) yield return new TextRun(plain);
                        continue;
                    }
                    if (ProjectedEquation(run) is { } equation)
                    {
                        int marker = content.IndexOf(TextEquation.Anchor);
                        if (marker >= 0 && (equations ??= []).Add(equation.Id))
                        {
                            if (StripPictureCharacters(content[..marker]) is { Length: > 0 } before) yield return new TextRun(before);
                            yield return TextRun.FromEquation(equation);
                            if (StripPictureCharacters(content[(marker + 1)..]) is { Length: > 0 } after) yield return new TextRun(after);
                        }
                        else if (StripPictureCharacters(content) is { Length: > 0 } plain) yield return new TextRun(plain);
                        continue;
                    }
                    var picture = ProjectedPicture(run);
                    if (picture is not null)
                    {
                        int replacement = content.IndexOf(PictureReplacement);
                        if (replacement >= 0 && (pictures ??= []).Add(picture.Id))
                        {
                            string before = StripPictureCharacters(content[..replacement]);
                            string after = StripPictureCharacters(content[(replacement + 1)..]);
                            if (before.Length != 0) yield return new TextRun(before);
                            yield return TextRun.FromPicture(picture);
                            if (after.Length != 0) yield return new TextRun(after);
                        }
                        else if (StripPictureCharacters(content) is { Length: > 0 } text)
                            yield return new TextRun(text);
                        continue;
                    }

                    yield return new TextRun(IsLiteralPictureCharacter(run) ? content : StripPictureCharacters(content), ReadRunFormat(run));
                }
            }
        }
    }

    private void InsertBreakAtCaret(char marker)
    {
        if (!TryCommitPendingInput()) return;
        bool page = marker == TextParagraphPagination.PageBreak;
        if (Session?.Snapshot.Document is not TextDocument document || ReadNavigationRange(document) is not { } range || !page && range.Length > 0)
        {
            Report?.Invoke(page ? "请在一段正文中放置光标或选择文字后插入分页符。" : "请将光标放在正文中插入分栏符。");
            return;
        }
        if (Execute(WordSdk.CreateBreakEdit(range.ParagraphId, range.Start, range.Length, marker, CurrentRevisionAuthor)))
            NavigateTo(range.ParagraphId, range.Start + 1, 0);
    }

    private sealed record RunStyleProjection(TextFormat Original, TextFormat Display);

    private static readonly DependencyProperty RunStyleProjectionProperty = DependencyProperty.RegisterAttached(
        "RunStyleProjection", typeof(RunStyleProjection), typeof(WordEditor), new PropertyMetadata(null));

    private static TextFormat ReadLocalRunFormat(Run run)
    {
        var localSize = run.ReadLocalValue(TextElement.FontSizeProperty);
        var font = run.ReadLocalValue(TextElement.FontFamilyProperty) as FontFamily;
        var color = run.ReadLocalValue(TextElement.ForegroundProperty) as SolidColorBrush;
        var weight = run.ReadLocalValue(TextElement.FontWeightProperty);
        var slant = run.ReadLocalValue(TextElement.FontStyleProperty);
        var decorations = run.ReadLocalValue(TextElement.TextDecorationsProperty);
        bool bold = Equals(weight, FontWeights.Bold), italic = Equals(slant, FontStyles.Italic);
        bool underlined = decorations is TextDecorationCollection { Count: > 0 };
        return new TextFormat(font?.Source, localSize is double size ? size / DipsPerPoint : null,
            color is null ? null : $"#{color.Color.R:X2}{color.Color.G:X2}{color.Color.B:X2}", bold, italic, underlined)
        {
            SnapToGrid = run.GetValue(RunSnapToGridProperty) as bool?,
            ExplicitOverrides = (!bold && weight is FontWeight ? TextFormatOverride.Bold : TextFormatOverride.None) |
                (!italic && slant is FontStyle ? TextFormatOverride.Italic : TextFormatOverride.None) |
                (!underlined && !ReferenceEquals(decorations, DependencyProperty.UnsetValue) ? TextFormatOverride.Underline : TextFormatOverride.None)
        };
    }

    private static TextFormat ReadRunFormat(Run run)
    {
        var local = ReadLocalRunFormat(run);
        if (run.GetValue(RunStyleProjectionProperty) is not RunStyleProjection projection) return local;
        var original = projection.Original;
        var display = projection.Display;
        if (local == display) return original;
        var edited = display.ExplicitOverrides ^ local.ExplicitOverrides;
        if (display.Bold != local.Bold) edited |= TextFormatOverride.Bold;
        if (display.Italic != local.Italic) edited |= TextFormatOverride.Italic;
        if (display.Underline != local.Underline) edited |= TextFormatOverride.Underline;
        return original with
        {
            Font = local.Font == display.Font ? original.Font : local.Font,
            Fonts = local.Font == display.Font ? original.Fonts : null,
            Color = local.Color == display.Color ? original.Color : local.Color,
            ThemeColor = local.Color == display.Color ? original.ThemeColor : null,
            PointSize = local.PointSize == display.PointSize ? original.PointSize : local.PointSize,
            Bold = edited.HasFlag(TextFormatOverride.Bold) ? local.Bold : original.Bold,
            Italic = edited.HasFlag(TextFormatOverride.Italic) ? local.Italic : original.Italic,
            Underline = edited.HasFlag(TextFormatOverride.Underline) ? local.Underline : original.Underline,
            SnapToGrid = local.SnapToGrid,
            ExplicitOverrides = (original.ExplicitOverrides & ~edited) | (local.ExplicitOverrides & edited)
        };
    }

    private static Run PresentRun(TextRun model, TextFormat? effective = null)
    {
        var format = effective ?? model.Format;
        var run = new Run(model.Text);
        if (format.Font is { } font) run.FontFamily = new FontFamily(font);
        if (format.PointSize is { } size) run.FontSize = size * DipsPerPoint;
        if (format.Color is { } color) run.Foreground = UiState.Brush(color);
        if (TextCharacterEffects.Color(format.Highlight) is { } highlight) run.Background = UiState.Brush(highlight);
        if (format.Baseline is { } baseline)
            run.BaselineAlignment = baseline switch
            {
                TextBaseline.Superscript => BaselineAlignment.Superscript,
                TextBaseline.Subscript => BaselineAlignment.Subscript,
                _ => BaselineAlignment.Baseline
            };
        if (format.Bold) run.FontWeight = FontWeights.Bold;
        else if (effective is not null || format.ExplicitOverrides.HasFlag(TextFormatOverride.Bold)) run.FontWeight = FontWeights.Normal;
        if (format.Italic) run.FontStyle = FontStyles.Italic;
        else if (effective is not null || format.ExplicitOverrides.HasFlag(TextFormatOverride.Italic)) run.FontStyle = FontStyles.Normal;
        if (format.Underline) run.TextDecorations = TextDecorations.Underline;
        else if (effective is not null || format.ExplicitOverrides.HasFlag(TextFormatOverride.Underline)) run.TextDecorations = new TextDecorationCollection();
        if (format.SnapToGrid is { } snap) run.SetValue(RunSnapToGridProperty, snap);
        if (effective is not null || model.Format is { Highlight: not null } or { Baseline: not null } or
            { CharacterSpacing: not null } or { Emphasis: not null } or { Hidden: not null })
            run.SetValue(RunStyleProjectionProperty, new RunStyleProjection(model.Format, ReadLocalRunFormat(run)));
        return run;
    }

    private static void ApplyRole(Paragraph paragraph, ParagraphRole role, TextListMarker? marker = null, TextStyleProperties? style = null,
        TextParagraphLayout? layout = null, double? tabWidth = null)
    {
        (double size, bool bold, double top, double bottom) = role switch
        {
            ParagraphRole.Title => (29, true, 0, 17),
            ParagraphRole.Heading => (18, true, 9, 8),
            ParagraphRole.Subheading => (14, true, 6, 6),
            ParagraphRole.Caption => (10, false, 3, 8),
            _ => (11.5, false, 0, 8)
        };
        paragraph.FontSize = (style?.PointSize ?? size) * DipsPerPoint;
        paragraph.FontWeight = (style?.Bold ?? bold) ? FontWeights.Bold : FontWeights.Normal;
        if (style?.Font is { } font) paragraph.FontFamily = new FontFamily(font);
        else paragraph.ClearValue(TextElement.FontFamilyProperty);
        if (style?.Italic == true) paragraph.FontStyle = FontStyles.Italic;
        else paragraph.ClearValue(TextElement.FontStyleProperty);
        if (style?.Underline == true) paragraph.TextDecorations = TextDecorations.Underline;
        else paragraph.ClearValue(TextElement.TextDecorationsProperty);
        if (style?.Color is { } color) paragraph.Foreground = UiState.Brush(color);
        else if (role == ParagraphRole.Caption) paragraph.Foreground = UiState.Brush("#4A5E56");
        else paragraph.ClearValue(TextElement.ForegroundProperty);
        double normal = layout?.LeftIndent ?? marker?.TextIndent ?? 0;
        double first = layout?.FirstLineIndent ?? -(marker?.HangingIndent ?? 0);
        if (layout?.RightToLeft is { } direction)
            paragraph.FlowDirection = direction ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        else
            paragraph.ClearValue(Block.FlowDirectionProperty);
        bool rtl = layout?.RightToLeft == true;
        double start = (normal + Math.Min(0, first)) * DipsPerPoint, end = (layout?.RightIndent ?? 0) * DipsPerPoint;
        paragraph.Margin = new Thickness(rtl ? end : start, layout?.SpaceBefore * DipsPerPoint ?? style?.SpaceBefore * DipsPerPoint ?? top,
            rtl ? start : end, layout?.SpaceAfter * DipsPerPoint ?? style?.SpaceAfter * DipsPerPoint ?? bottom);
        var spacing = layout?.LineSpacing;
        paragraph.LineHeight = spacing?.Rule is TextLineSpacingRule.AtLeast or TextLineSpacingRule.Exact
            ? spacing.Value * DipsPerPoint : double.NaN;
        paragraph.LineStackingStrategy = spacing?.Rule == TextLineSpacingRule.Exact ? LineStackingStrategy.BlockLineHeight : LineStackingStrategy.MaxHeight;
        List<string> css =
        [
            "white-space: pre-wrap",
            FormattableString.Invariant($"tab-size: {(tabWidth ?? TextParagraphLayout.StandardTabWidth) * DipsPerPoint}px")
        ];
        if (first != 0)
            css.Add(FormattableString.Invariant($"text-indent: {Math.Abs(first) * DipsPerPoint}px{(first < 0 ? " hanging" : "")}"));
        if (spacing is { Rule: TextLineSpacingRule.Multiple })
            css.Add(FormattableString.Invariant($"line-height: {spacing.Value}"));
        if (marker is not null)
            css.Add("word-break: break-all");
        Css.SetStyle(paragraph, string.Join("; ", css));
    }

    private void Format(string setting)
    {
        if (!CanEdit || _editor is null)
            return;
        _typingGroup = Guid.Empty;
        var selection = _editor.Selection;
        var para = selection.Start.Paragraph;
        if (Enum.TryParse<ParagraphRole>(setting, out var selectedRole) &&
            Session?.Snapshot.Document is TextDocument { Styles: { } sheet })
        {
            CommitPendingInput();
            if (Session?.Snapshot.Document is TextDocument current && ReadNavigationRange(current) is { } range)
                ApplyRoleStyle(sheet, range.ParagraphId, selectedRole);
            _editor.Focus();
            return;
        }
        _projecting = true;
        try
        {
            if (Enum.TryParse<ParagraphRole>(setting, out var role) && para is not null)
            {
                var info = _paragraphMap.GetValue(para, _ => new ParagraphInfo(Guid.NewGuid(), ParagraphRole.Body));
                if (info.Role != role && info.Numbering is { ParagraphStyleId: not null } numbering)
                    info.Numbering = numbering with { ParagraphStyleId = null };
                info.Role = role;
                var document = Session?.Snapshot.Document as TextDocument;
                var model = document?.Paragraphs.FirstOrDefault(item => item.Id == info.Id);
                var layout = model is null ? null : TextStyleResolver.Layout(model, new TextStyleProperties(), info.Marker);
                ApplyRole(para, role, info.Marker, layout: layout, tabWidth: document?.DefaultTabWidth);
            }
            else if (Enum.TryParse<ParagraphAlignment>(setting, out var alignment) && para is not null)
            {
                para.TextAlignment = ToAlignment(alignment);
                if (_paragraphMap.TryGetValue(para, out var identity)) identity.AlignmentEdited = true;
            }
            else
            {
                TextRange current = selection.IsEmpty && para is not null ? new TextRange(para.ContentStart, para.ContentEnd) : selection;
                switch (setting)
                {
                    case "Bold":
                        current.ApplyPropertyValue(TextElement.FontWeightProperty,
                            Equals(current.GetPropertyValue(TextElement.FontWeightProperty), FontWeights.Bold) ? FontWeights.Normal : FontWeights.Bold);
                        break;
                    case "Italic":
                        current.ApplyPropertyValue(TextElement.FontStyleProperty,
                            Equals(current.GetPropertyValue(TextElement.FontStyleProperty), FontStyles.Italic) ? FontStyles.Normal : FontStyles.Italic);
                        break;
                    case "Underline":
                        current.ApplyPropertyValue(TextElement.TextDecorationsProperty,
                            current.GetPropertyValue(TextElement.TextDecorationsProperty) is TextDecorationCollection c && c.Count != 0
                                ? new TextDecorationCollection() : TextDecorations.Underline);
                        break;
                    case "Ink": current.ApplyPropertyValue(TextElement.ForegroundProperty, UiState.Brush("#226349")); break;
                }
            }
        }
        finally { _projecting = false; }
        Transfer();
        if (_editor is WordTextCanvas canvas) canvas.InvalidatePictures();
        _editor.Focus();
    }

    private void Paper(string change)
    {
        if (Session?.Snapshot.Document is TextDocument text && ResizePaper(text.Page, change) is { } page)
            ExecuteSectionEdit(new SetPageSetup(page));
    }

    private static PageSetup? ResizePaper(PageSetup page, string change)
    {
        bool horizontal = page.Width > page.Height;
        return change switch
        {
            "A4" => page with { Width = horizontal ? 841.89 : 595.28, Height = horizontal ? 595.28 : 841.89 },
            "Letter" => page with { Width = horizontal ? 792 : 612, Height = horizontal ? 612 : 792 },
            "Rotate" => page with { Width = page.Height, Height = page.Width },
            _ => null
        };
    }

    private static TextAlignment ToAlignment(ParagraphAlignment alignment) => alignment switch
    {
        ParagraphAlignment.Center => TextAlignment.Center, ParagraphAlignment.Right => TextAlignment.Right,
        ParagraphAlignment.Justify => TextAlignment.Justify, _ => TextAlignment.Left
    };
    private static ParagraphAlignment FromAlignment(TextAlignment alignment) => alignment switch
    {
        TextAlignment.Center => ParagraphAlignment.Center, TextAlignment.Right => ParagraphAlignment.Right,
        TextAlignment.Justify => ParagraphAlignment.Justify, _ => ParagraphAlignment.Left
    };

    private sealed class ParagraphInfo(Guid id, ParagraphRole role, TextListAssignment? numbering = null, TextListMarker? marker = null)
    {
        internal Guid Id { get; } = id;
        internal ParagraphRole Role { get; set; } = role;
        internal TextListAssignment? Numbering { get; set; } = numbering;
        internal TextListMarker? Marker { get; } = marker;
        internal ParagraphAlignment ProjectedAlignment { get; set; }
        internal bool AlignmentEdited { get; set; }
    }

    public override void Dispose()
    {
        _restoredView = null;
        BindViewScroll(null);
        UnbindComments();
        UnbindProofing();
        UnbindChartData();
        UnbindRevisions();
        UnbindVersionReview();
        UnbindDecorations();
        UnbindNotes();
        _noteLocation.Dispose();
        _revisionLocation.Dispose();
        _commentLocation.Dispose();
        _fieldRequest.Dispose();
        UnbindReferences();
        UnbindStyleInspector();
        _referenceLocation.Dispose();
        DisposeOutline();
        _tools.Equations.Dispose();
        _tools.ContentControls.Dispose();
        _tools.Protection.Dispose();
        _tools.MailMerge.Dispose();
        _tools.Mailing.Dispose();
        _tools.Figures.Dispose();
        _tools.Search.Dispose();
        Unloaded -= StopSpeechOnUnload;
        _tools.Speech.Reset();
        _searchLocation.Dispose();
        _tools.Statistics.Dispose();
        _tools.Fonts.Dispose();
        _statisticsPane = null;
        if (_pageView is not null)
        {
            _pageView.Dismissed -= DismissPageView;
            _pageView.PagePointPressed -= FigurePagePoint;
            _pageView.Dispose();
            _pageView = null;
        }
        CloseInlineCellDraft();
        UnbindInlineCellEditor();
        ClearDocumentView();
        base.Dispose();
    }

    private sealed class TextTools : Bindable
    {
        private readonly WordEditor _owner;
        private bool _listToolsVisible;
        private string _paper = "A4 · 纵向", _toolbarTab = "Home";

        internal TextTools(WordEditor owner)
        {
            _owner = owner;
            Search = new(owner);
            Speech = new(owner);
            Statistics = new(owner);
            Fonts = new(owner);
            SearchCommand = new(owner.Find, () => owner.Session is not null);
            ToolbarTabCommand = new(value =>
            {
                if (value is not ("Home" or "Insert" or "Layout" or "Review") || !Set(ref _toolbarTab, (string)value)) return;
                Notify(nameof(HomeCurrent)); Notify(nameof(InsertCurrent)); Notify(nameof(LayoutCurrent)); Notify(nameof(ReviewCurrent));
                Notify(nameof(HomeTools)); Notify(nameof(InsertTools)); Notify(nameof(LayoutTools)); Notify(nameof(ReviewTools));
                Notify(nameof(ListToolsVisibility));
            });
            Pictures = new PictureTools(owner);
            Figures = new FigureTools(owner);
            Navigation = new NavigationTools(owner);
            Sections = new SectionTools(owner);
            Equations = new EquationTools(owner);
            ContentControls = new ContentControlTools(owner);
            Protection = new ProtectionTools(owner);
            MailMerge = new MailMergeTools(owner);
            Mailing = new MailingTools(owner);
            PageBands = new HeaderFooterTools(owner, () =>
            {
                if (!Pictures.Close()) return false;
                TablesVisible = false;
                Navigation.Close();
                Sections.Close();
                Equations.Close();
                ContentControls.Close();
                Protection.Close();
                MailMerge.Close();
                Mailing.Close();
                owner.CloseReferences();
                return true;
            });
            FormatCommand = new(value => { if (value is string setting) owner.Format(setting); }, _ => owner.CanEdit);
            ListCommand = new(value => { if (value is string setting) owner.ChangeList(setting); }, _ => owner.CanEdit);
            ToggleListToolsCommand = new(() => ListToolsVisible = !ListToolsVisible);
            OpenPageViewCommand = new(owner.OpenPageView, () => owner._pageView is not null && owner.Session is not null && !owner.IsPageViewOpen);
            ToggleOutlineCommand = new(owner.ToggleOutline, () => owner._outline is not null && owner.Session is not null);
            ToggleCommentsCommand = new(owner.ToggleComments, () => owner._comments is not null && owner.Session is not null);
            ToggleProofingCommand = new(owner.ToggleProofing, () => owner._proofing is not null && owner.Session is not null);
            ToggleRevisionsCommand = new(owner.ToggleRevisions, () => owner._revisions is not null && owner.Session is not null);
            ToggleVersionReviewCommand = new(owner.ToggleVersionReview, () => owner._versionReview is not null && owner.Session is not null);
            ToggleDecorationsCommand = new(owner.ToggleDecorations, () => owner._decorations is not null && owner.Session is not null);
            ToggleNotesCommand = new(owner.ToggleNotes, () => owner._notes is not null && owner.Session is not null);
            ToggleReferencesCommand = new(owner.ToggleReferences, () => owner._references is not null && owner.Session is not null);
            ToggleStylesCommand = new(owner.ToggleStyleInspector, () => owner._styles is not null && owner.Session is not null);
            UpdateFieldsCommand = new(() => _ = owner.RunFieldCommandAsync(), () => owner.CanEdit && !owner._workingFields);
            InsertContentsCommand = new(() => _ = owner.RunFieldCommandAsync(new WordTableOfContentsOptions()), () => owner.CanEdit && !owner._workingFields);
            PaperCommand = new(value => { if (value is string setting) owner.Paper(setting); }, _ => owner.CanEdit);
            InsertTableCommand = new(owner.InsertTable, () => owner.CanEdit);
            ToggleTablesCommand = new(() =>
            {
                if (!PageBands.IsOpen || PageBands.Close()) TablesVisible = !TablesVisible;
            });
        }

        public WorksCommand FormatCommand { get; }
        public WorksCommand ListCommand { get; }
        public WorksCommand ToggleListToolsCommand { get; }
        public WorksCommand OpenPageViewCommand { get; }
        public WorksCommand ToggleOutlineCommand { get; }
        public WorksCommand ToggleCommentsCommand { get; }
        public WorksCommand ToggleProofingCommand { get; }
        public WorksCommand ToggleRevisionsCommand { get; }
        public WorksCommand ToggleVersionReviewCommand { get; }
        public WorksCommand ToggleDecorationsCommand { get; }
        public WorksCommand ToggleNotesCommand { get; }
        public WorksCommand ToggleReferencesCommand { get; }
        public WorksCommand ToggleStylesCommand { get; }
        public WorksCommand UpdateFieldsCommand { get; }
        public WorksCommand InsertContentsCommand { get; }
        internal void RefreshMode()
        {
            Notify(nameof(EditingVisibility));
            Search.RefreshMode();
            Notify(nameof(ListToolsVisibility));
        }
        public Visibility EditingVisibility => UiState.Visible(!_owner.IsPageViewOpen);
        public int RibbonActionRow { get; private set; }
        public Visibility PaperLabelVisibility { get; private set; } = Visibility.Visible;
        internal void ArrangeRibbon(double width)
        {
            int row = width < 532 ? 1 : 0;
            var paper = UiState.Visible(width >= 785);
            if (RibbonActionRow != row) { RibbonActionRow = row; Notify(nameof(RibbonActionRow)); }
            if (PaperLabelVisibility != paper) { PaperLabelVisibility = paper; Notify(nameof(PaperLabelVisibility)); }
        }
        public bool ListToolsVisible
        {
            get => _listToolsVisible;
            private set { if (Set(ref _listToolsVisible, value)) Notify(nameof(ListToolsVisibility)); }
        }
        public Visibility ListToolsVisibility => UiState.Visible(ListToolsVisible && HomeCurrent && !_owner.IsPageViewOpen);
        public SearchTools Search { get; }
        public SpeechTools Speech { get; }
        public StatisticsTools Statistics { get; }
        public DocumentFontTools Fonts { get; }
        public WorksCommand SearchCommand { get; }
        public WorksCommand ToolbarTabCommand { get; }
        public bool HomeCurrent => _toolbarTab == "Home";
        public bool InsertCurrent => _toolbarTab == "Insert";
        public bool LayoutCurrent => _toolbarTab == "Layout";
        public bool ReviewCurrent => _toolbarTab == "Review";
        public Visibility HomeTools => UiState.Visible(HomeCurrent);
        public Visibility InsertTools => UiState.Visible(InsertCurrent);
        public Visibility LayoutTools => UiState.Visible(LayoutCurrent);
        public Visibility ReviewTools => UiState.Visible(ReviewCurrent);
        public HeaderFooterTools PageBands { get; }
        public NavigationTools Navigation { get; }
        public PictureTools Pictures { get; }
        public FigureTools Figures { get; }
        public SectionTools Sections { get; }
        public EquationTools Equations { get; }
        public ContentControlTools ContentControls { get; }
        public ProtectionTools Protection { get; }
        public MailMergeTools MailMerge { get; }
        public MailingTools Mailing { get; }
        public WorksCommand PaperCommand { get; }
        public WorksCommand InsertTableCommand { get; }
        public WorksCommand ToggleTablesCommand { get; }
        private bool _tablesVisible;
        public bool TablesVisible
        {
            get => _tablesVisible;
            set
            {
                if (value && !Pictures.Close()) return;
                if (!Set(ref _tablesVisible, value)) return;
                if (value)
                {
                    Navigation.Close();
                    Sections.Close();
                    Protection.Close();
                    MailMerge.Close();
                    Mailing.Close();
                    _owner.CloseReferences();
                    if (_owner._selectedBodyCell is { } selected)
                        _owner._tables?.SelectInlineCell(selected, focus: false);
                }
                else if (_owner._editor is WordTextCanvas canvas)
                    canvas.SetInlineTableSelection(_owner._selectedBodyCell is { } current ? (current.TableId, current.Address) : null);
                Notify(nameof(TableVisibility));
            }
        }
        public Visibility TableVisibility => UiState.Visible(TablesVisible);
        public string PaperLabel { get => _paper; private set => Set(ref _paper, value); }
        internal void SetPage(PageSetup page)
        {
            string size = Math.Abs(Math.Min(page.Width, page.Height) - 595.28) < 1 ? "A4" :
                Math.Abs(Math.Min(page.Width, page.Height) - 612) < 1 ? "Letter" : "自定义";
            PaperLabel = $"{size} · {(page.Width > page.Height ? "横向" : "纵向")}";
        }
        internal void Refresh()
        {
            FormatCommand.Requery(); ListCommand.Requery(); PaperCommand.Requery(); InsertTableCommand.Requery();
            SearchCommand.Requery();
            Search.Requery();
            Statistics.ToggleCommand.Requery();
            Fonts.Requery();
            OpenPageViewCommand.Requery();
            Speech.Open.Requery();
            ToggleOutlineCommand.Requery();
            ToggleCommentsCommand.Requery();
            ToggleProofingCommand.Requery();
            ToggleRevisionsCommand.Requery();
            ToggleVersionReviewCommand.Requery();
            ToggleDecorationsCommand.Requery();
            ToggleNotesCommand.Requery();
            ToggleReferencesCommand.Requery();
            ToggleStylesCommand.Requery();
            if (_owner.Session?.Snapshot.Document is TextDocument document) _owner.RefreshReferences(document);
            UpdateFieldsCommand.Requery();
            InsertContentsCommand.Requery();
            PageBands.RefreshCommands();
            Navigation.UpdateCommands();
            Pictures.Requery();
            Figures.Requery();
            Sections.Requery();
            Equations.Requery();
            ContentControls.Requery();
            Protection.Requery();
            MailMerge.Requery();
            Mailing.Requery();
        }
    }
}
