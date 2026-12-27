using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor : DocumentPane
{
    private readonly PresentationTools _tools;
    private readonly RasterImageStore _images = new();
    /// <summary>Decoded pictures shared by the slide canvas and its thumbnails.</summary>
    public IRasterImageCache ImageCache => _images;
    private SlideStage? _stage;
    private SlideReviewPane? _reviewPane;
    private SlideCommentsPane? _commentsPane;
    private SlideAnimationPane? _animationPane;
    private SlideVideoPane? _videoPane;
    private SlideChartPane? _chartPane;
    private PresentationDocument? _document;
    private SlideShowSession? _show;
    private int _index;
    private Guid? _picked;
    private ImmutableHashSet<Guid> _selection = ImmutableHashSet<Guid>.Empty;
    private bool _updatingInspector;

    static PowerPointEditor() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PowerPointEditor), new FrameworkPropertyMetadata(typeof(PowerPointEditor)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PresentationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(VideoTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProtectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SearchTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideSearchRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideThumbnail))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SectionTools.SectionGroup))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PageSizeTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideTableTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideActionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ZoomTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ZoomSectionChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideTransitionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideReviewTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideCommentTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AnimationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ChartTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DiagramTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReadingOrderTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MediaTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RichTextTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ListMarkerFields))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(EquationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LayoutTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DesignTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DesignTools.ArtworkTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DesignTools.PlaceholderLayoutTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DesignTools.ColorSchemeTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ShapeEffectTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PictureTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PictureMaskChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PictureCompressionTools))]
    public PowerPointEditor() : base(DocumentKind.Presentation)
    {
        _tools = new PresentationTools(this);
        SizeChanged += (_, e) => { if (e.WidthChanged) ResizeWorkspace(); };
        TemplateState = _tools;
    }

    public override void OnApplyTemplate()
    {
        _videoPane?.SetTemplateState(null);
        _reviewPane?.SetTemplateState(null);
        _commentsPane?.SetTemplateState(null);
        _animationPane?.SetTemplateState(null);
        _chartPane?.SetTemplateState(null);
        _diagramPane?.SetTemplateState(null);
        _accessibilityPane?.SetTemplateState(null);
        _mediaPane?.SetTemplateState(null);
        _richTextPane?.SetTemplateState(null);
        _equationPane?.SetTemplateState(null);
        _layoutPane?.SetTemplateState(null);
        if (_stage is not null)
        {
            _stage.CancelPictureCrop();
            _stage.PictureCropChanged -= _tools.Picture.Refresh;
            _stage.PictureCropCompleted = null;
            _stage.SelectionChanged -= Picked;
            _stage.TransformCompleted -= TransformObjects;
            _stage.ConnectorCompleted -= CommitConnector;
            _stage.ConnectorModeChanged -= _tools.NotifyConnectorMode;
            _stage.CancelConnectorInput();
            _stage.GuidesCompleted -= EditGuides;
            _stage.CommitCanvasInput = null;
            _stage.RemoveRequested -= DeleteObject;
            _stage.ClearCellRequested -= ClearTableCell;
            _stage.PasteRequested -= PasteRequested;
            _stage.CopyObjectRequested = null;
            _stage.CopyPictureRequested -= CopyPictureRequested;
            _stage.DragOver -= PictureDragOver;
            _stage.Drop -= PictureDrop;
        }
        base.OnApplyTemplate();
        _reviewPane = GetTemplateChild("PART_SlideReview") as SlideReviewPane;
        _reviewPane?.SetTemplateState(_tools.Review);
        _commentsPane = GetTemplateChild("PART_SlideComments") as SlideCommentsPane;
        _commentsPane?.SetTemplateState(_tools.Comments);
        _animationPane = GetTemplateChild("PART_SlideAnimations") as SlideAnimationPane;
        _animationPane?.SetTemplateState(_tools.Animations);
        _videoPane = GetTemplateChild("PART_VideoWorkspace") as SlideVideoPane;
        _videoPane?.SetTemplateState(_tools.Video);
        if (_videoPane is null) _tools.Video.Reset();
        _chartPane = GetTemplateChild("PART_SlideCharts") as SlideChartPane;
        _chartPane?.SetTemplateState(_tools.Charts);
        _diagramPane = GetTemplateChild("PART_SlideDiagrams") as SlideDiagramPane;
        _diagramPane?.SetTemplateState(_tools.Diagrams);
        _mediaPane = GetTemplateChild("PART_SlideMedia") as SlideMediaPane;
        _mediaPane?.SetTemplateState(_tools.Media);
        if (_mediaPane is null) _tools.Media.Close();
        _richTextPane = GetTemplateChild("PART_SlideRichText") as SlideRichTextPane;
        _richTextPane?.SetTemplateState(_tools.RichText);
        if (_richTextPane is null) _tools.RichText.Close();
        _equationPane = GetTemplateChild("PART_SlideEquation") as SlideEquationPane;
        _equationPane?.SetTemplateState(_tools.Equations);
        if (_equationPane is null) _tools.Equations.Close();
        _layoutPane = GetTemplateChild("PART_SlideLayout") as SlideLayoutPane;
        _layoutPane?.SetTemplateState(_tools.Layout, _tools.Layout.Design, _tools.Layout.ObjectNameInput);
        if (_layoutPane is null) _tools.Layout.Close();
        _accessibilityPane = GetTemplateChild("PART_SlideAccessibility") as SlideAccessibilityPane;
        _accessibilityPane?.SetTemplateState(_tools.ReadingOrder);
        if (_accessibilityPane is null)
        {
            _tools.ReadingOrder.Close();
            _tools.NotifyInspectorMode();
        }
        _stage = GetTemplateChild("PART_Stage") as SlideStage;
        BindSearchParts();
        _tableTextBox = GetTemplateChild("PART_TableText") as TextBox;
        if (_stage is not null)
        {
            _stage.PictureCropChanged += _tools.Picture.Refresh;
            _stage.PictureCropCompleted = ApplyPictureCrop;
            _stage.SelectionChanged += Picked;
            _stage.TransformCompleted += TransformObjects;
            _stage.ConnectorCompleted += CommitConnector;
            _stage.ConnectorModeChanged += _tools.NotifyConnectorMode;
            _stage.GuidesCompleted += EditGuides;
            _stage.CommitCanvasInput = TryCommitInput;
            _stage.RemoveRequested += DeleteObject;
            _stage.ClearCellRequested += ClearTableCell;
            _stage.PasteRequested += PasteRequested;
            _stage.CopyObjectRequested = () => TryCopySelectedShapes() || TryCopyChart() || TryCopyTable(wholeSelection: true);
            _stage.CopyPictureRequested += CopyPictureRequested;
            _stage.DragOver += PictureDragOver;
            _stage.Drop += PictureDrop;
        }
        UpdateStage(refreshThumbnails: true);
    }

    protected override void Refresh(DocumentSnapshot snapshot)
    {
        if (snapshot.Document is not PresentationDocument deck)
            return;
        Guid? previous = CurrentSlide?.Id;
        _document = deck;
        _images.Update(deck.Assets);
        if (previous is { } id && deck.Slides.FirstOrDefault(slide => slide.Id == id) is { } existing)
            _index = deck.Slides.IndexOf(existing);
        _index = Math.Clamp(_index, 0, deck.Slides.Length - 1);
        _tools.Review.Observe(snapshot);
        UpdateStage(refreshThumbnails: true);
        _tools.Search.Observe(snapshot);
        _tools.Video.Observe(snapshot);
    }

    protected override void SessionChanged()
    {
        _tools.Search.Close(activate: false);
        _tools.Video.Reset();
        _tools.Picture.Compression.Close();
        _tools.Picture.CancelTransparency();
        _stage?.CancelPictureCrop();
        _show?.Dispose();
        _tools.Sections.Reset();
        _tools.PageSize.Close();
        _tools.Protection.Close();
        _tools.CustomShows.Close();
        _tools.ZoomNavigation.Close();
        _tools.Review.Close();
        _tools.Comments.Close(resetDraft: true);
        _tools.Animations.Close();
        _tools.Charts.Close();
        _tools.Diagrams.Close();
        _tools.ReadingOrder.Close();
        _tools.Media.Close();
        _tools.RichText.Close();
        _tools.Equations.Close();
        _tools.Layout.Close();
        _tools.Layout.ClearLayerFocus();
        _selection = ImmutableHashSet<Guid>.Empty;
        _tableCellObject = null;
        if (Session is null) ClearDocumentView();
        _tools.ResetRibbon();
        _tools.NotifyInspectorMode();
        _tools.Requery();
    }

    private void ClearDocumentView()
    {
        _document = null;
        _index = 0;
        _picked = null;
        _selection = ImmutableHashSet<Guid>.Empty;
        _tableSelection = _tableFocus = _tableAnchor = null;
        _tableCellObject = null;
        _stage?.ClearScene();
        _tools.ClearSlides();
        _tools.SlideLabel = "";
        SetStatus("");
        SetSelectionSummary("");
        LoadInspector();
        _images.Dispose();
    }

    protected override void OnZoomChanged() { if (_stage is not null) _stage.Zoom = Zoom; }
    public override void Activate()
    {
        if (_tools.Video.IsOpen) _videoPane?.FocusWorkspace();
        else if (_tools.Diagrams.IsOpen) _diagramPane?.FocusLabel(false);
        else _stage?.Focus();
    }

    public override void Find() => OpenSearch(replace: false);

    public override bool HasPendingInput => _tools.InspectorDirty || _tools.Table.Dirty || _tools.Actions.Dirty ||
        _tools.Transitions.Dirty || _tools.RichText.Dirty || _tools.Diagrams.Dirty || _stage?.HasPendingEdit == true || _pastingImages || _reviewingClipboard;

    public override void CommitPendingInput() => TryCommitPendingInput();
    public override bool TryCommitPendingInput() => TryCommitInput() && _tools.Picture.CommitTransparency() &&
        (_stage?.CommitPictureCrop() ?? true);

    private bool TryCommitInput() =>
        ((!_tools.InspectorDirty && !_tools.Table.Dirty && !_tools.Actions.Dirty && !_tools.Transitions.Dirty) || ApplyInspector()) &&
        _tools.RichText.ApplyDraft() && _tools.Diagrams.ApplyDraft();

    private bool CanEdit => Session is { IsReadOnly: false };
    private Slide? CurrentSlide => _document is { } document && _index >= 0 && _index < document.Slides.Length
        ? document.Slides[_index] : null;
    private SlideObject? SelectedObject => _picked is { } id ? CurrentSlide?.Objects.FirstOrDefault(shape => shape.Id == id && !shape.Hidden) : null;
    private SlideObjectLocation? SelectedGroupMember => CurrentSlide is { } slide &&
        _tools.Layout.FocusedLocation(slide) is { Parent: not null, IsVisible: true, CanTransform: true } member ? member : null;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.C && e.KeyboardModifiers == ModifierKeys.Control &&
            _layoutPane?.IsKeyboardFocusWithin == true &&
            e.OriginalSource is WorkButton { DataContext: LayoutTools.ObjectEntry layer } row &&
            ReferenceEquals(row.Command, layer.Activate))
            e.Handled = TryCopySelectedShapes(layer.Id) ||
                layer.Id == ChartForCopy?.Id && TryCopyChart() || layer.Id == TableForCopy?.Id && TryCopyTable();
    }

    private void UpdateStage(bool refreshThumbnails)
    {
        if (_document is not { } document || CurrentSlide is not { } slide)
            return;
        _selection = _selection.Intersect(slide.Objects.Where(item => !item.Hidden).Select(item => item.Id));
        if (SelectedObject is null)
            _picked = slide.Objects.LastOrDefault(item => _selection.Contains(item.Id))?.Id;
        else if (!_selection.Contains(_picked!.Value)) _selection = ImmutableHashSet.Create(_picked.Value);
        if (_picked is not null) _tools.Layout.ClearLayerFocus();
        NormalizeTablePosition();
        _stage?.SetScene(slide, document.Width, document.Height, _picked, _selection,
            _tableCellObject is { } cellObject && cellObject == _picked ? _tableSelection : null, _tableFocus, !CanEdit, _images,
            document.ViewSettings ?? SlideViewSettings.Default, document.VisualAssets, _tools.Layout.FocusedLocation(slide));
        OnZoomChanged();
        SetStatus($"幻灯片 {_index + 1} / {document.Slides.Length}" + (slide.Hidden ? " · 隐藏" : ""));
        _tools.SlideLabel = $"第 {_index + 1} 张";
        _tools.HiddenLabel = slide.Hidden ? "取消隐藏" : "隐藏";
        if (refreshThumbnails)
            _tools.SetSlides(document, _index);
        else
            _tools.Highlight(_index);
        LoadInspector();
        _tools.Comments.Refresh();
        _tools.Animations.Refresh();
        _tools.Charts.Refresh();
        _tools.Diagrams.Refresh();
        _tools.ReadingOrder.Refresh();
        _tools.Media.Refresh();
        _tools.RichText.Refresh();
        _tools.Equations.Refresh();
        _tools.Layout.Refresh();
        _tools.Picture.Refresh();
        _tools.Effects.Refresh();
        _tools.PageSize.Refresh(document, slide);
        _tools.ZoomNavigation.Refresh(document, slide, SelectedObject);
        _tools.Requery();
    }

    private void Select(int index)
    {
        if (_document is null || index < 0 || index >= _document.Slides.Length) return;
        if (_index == index)
        {
            _tools.Sections.RevealSlide(CurrentSlide?.Id);
            if (_tools.PagesActive) _tools.SetSide("");
            return;
        }
        if (!TryCommitInput())
            return;
        _index = index;
        _picked = null;
        _tools.Layout.ClearLayerFocus();
        _tableSelection = _tableFocus = _tableAnchor = null;
        _tools.Sections.RevealSlide(CurrentSlide?.Id);
        if (_tools.PagesActive && _tools.Search.Visibility != Visibility.Visible) _tools.SetSide("");
        UpdateStage(refreshThumbnails: false);
    }

    private void Select(Guid id)
    {
        if (_document?.Slides.FirstOrDefault(slide => slide.Id == id) is { } slide)
            Select(_document.Slides.IndexOf(slide));
    }

    private void AddSlide(bool duplicate)
    {
        if (!TryCommitInput() || _document is not { } doc || CurrentSlide is not { } slide)
            return;
        if (duplicate)
        {
            Guid id = Guid.NewGuid();
            if (Execute(new DuplicatePresentationSlide(slide.Id, id))) Select(id);
            return;
        }
        var layout = doc.Design?.Layouts.FirstOrDefault(item => item.Id == slide.Design?.LayoutId);
        var next = layout is not null ? PowerPointSdk.CreateFromLayout(layout) : DocumentFactory.CreateSlide();
        if (Execute(PowerPointSdk.PlanInsertSlide(doc, _index + 1, next)))
            Select(next.Id);
    }

    private void RemoveSlide()
    {
        if (_document is not { } deck || deck.Slides.Length <= 1)
            return;
        _picked = null;
        _tools.InspectorDirty = false;
        _tools.Actions.Dirty = false;
        _tools.Transitions.Dirty = false;
        Execute(new SetSlides(deck.Slides.RemoveAt(_index)));
    }

    private void Reorder(int delta)
    {
        if (!TryCommitInput() || _document is not { } doc || CurrentSlide is not { } current || _index + delta < 0 || _index + delta >= doc.Slides.Length)
            return;
        if (Execute(PowerPointSdk.PlanMoveSlide(doc, current.Id, _index + delta))) _tools.Sections.RevealSlide(current.Id);
    }

    private void ToggleHidden()
    {
        CommitPendingInput();
        if (CurrentSlide is { } slide)
            ChangeSlide(slide with { Hidden = !slide.Hidden });
    }

    private void Insert(string value)
    {
        if (!TryCommitInput() || !CanEdit || _document is not { } doc || CurrentSlide is not { } slide
            || !Enum.TryParse<SlideObjectKind>(value, out var kind) || kind is SlideObjectKind.Image or SlideObjectKind.Media)
            return;
        double width = doc.Width * (kind == SlideObjectKind.Text ? .43 : kind is SlideObjectKind.Table or SlideObjectKind.Chart ? .58 : .24);
        double height = doc.Height * (kind == SlideObjectKind.Text ? .13 : kind == SlideObjectKind.Chart ? .56 : .28);
        var bounds = new LogicalBounds((doc.Width - width) / 2, (doc.Height - height) / 2, width, height);
        var shape = new SlideObject(Guid.NewGuid(), kind, bounds, kind == SlideObjectKind.Text ? "输入文字" : "",
            Math.Clamp(doc.Height / 19, 10, 60), Fill: kind is not (SlideObjectKind.Text or SlideObjectKind.Line or SlideObjectKind.Table or SlideObjectKind.Chart) ? "#BFD7B3" : null)
        {
            Table = kind == SlideObjectKind.Table ? SlideTable.Create(3, 3, bounds.Width, bounds.Height) : null,
            Chart = kind == SlideObjectKind.Chart ? new SlideChart(WorksheetChartKind.Column, "季度趋势",
                ["第一季度", "第二季度", "第三季度", "第四季度"], [new SlideChartSeries("实际", [25, 38, 35, 52])]) : null
        };
        _tableSelection = _tableFocus = _tableAnchor = null;
        _picked = shape.Id;
        if (ChangeSlide(slide with { Objects = slide.Objects.Add(shape) }) && kind == SlideObjectKind.Chart)
            OpenChartPane();
    }

    private async Task InsertImageAsync()
    {
        CommitPendingInput();
        if (!CanEdit || _document is not { } doc || CurrentSlide is not { } slide || Window.GetWindow(this) is not { } owner)
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "插入图片", Filter = "图片（PNG、JPEG、SVG）|*.png;*.jpeg;*.jpg;*.svg|所有文件|*.*"
        };
        if (dialog.ShowDialog(owner) != true)
            return;
        try
        {
            if (Path.GetExtension(dialog.FileName).Equals(".svg", StringComparison.OrdinalIgnoreCase))
            {
                var vector = await SlideVisualAsset.OpenSvgAsync(dialog.FileName);
                InsertPreparedVisual(doc, slide, vector, null, Path.GetFileNameWithoutExtension(dialog.FileName));
                return;
            }
            var asset = await RasterAsset.OpenAsync(dialog.FileName);
            if (!ReferenceEquals(_document, doc) || CurrentSlide?.Id != slide.Id || !CanEdit)
            {
                Report?.Invoke("幻灯片在打开图片期间发生变化，请重新插入。");
                return;
            }
            var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image,
                PowerPointSdk.VisualBounds(doc, asset.PixelWidth, asset.PixelHeight),
                AssetId: asset.Id, AlternateText: Path.GetFileNameWithoutExtension(dialog.FileName));
            _picked = shape.Id;
            Execute(new SetSlides(doc.Slides.SetItem(_index, slide with { Objects = slide.Objects.Add(shape) }), [asset]));
        }
        catch (Exception error) { Report?.Invoke(error.Message); }
    }

    private void ResetCrop()
    {
        CommitPendingInput();
        if (SelectedObject is { Crop: not null } shape)
            ChangeShape(shape with { Crop = null });
    }

    private void Picked(object? sender, SlidePick pick)
    {
        if (!TryCommitInput())
            return;
        if (pick.Id is { } layerId && CurrentSlide is { } slide && !slide.Objects.Any(item => item.Id == layerId && !item.Hidden))
        {
            if (SlideObjectTree.Find(slide.Objects, layerId) is null) return;
            _tools.Layout.FocusLayer(layerId);
            _selection = ImmutableHashSet<Guid>.Empty;
            _picked = null;
            _tableSelection = _tableFocus = _tableAnchor = null;
            UpdateStage(refreshThumbnails: false);
            return;
        }
        _tools.Layout.ClearLayerFocus();
        Guid? previous = _picked;
        if (pick.Id is not { } id) _selection = ImmutableHashSet<Guid>.Empty;
        else _selection = pick.Mode switch
        {
            SlidePickMode.Add => _selection.Add(id),
            SlidePickMode.Remove => _selection.Remove(id),
            SlidePickMode.Toggle => _selection.Contains(id) ? _selection.Remove(id) : _selection.Add(id),
            SlidePickMode.Preserve => _selection,
            _ => ImmutableHashSet.Create(id)
        };
        _picked = pick.Id is { } candidate && _selection.Contains(candidate) ? candidate :
            previous is { } old && _selection.Contains(old) ? old : CurrentSlide?.Objects.LastOrDefault(item => _selection.Contains(item.Id))?.Id;
        bool sameObject = previous == _picked;
        if (!sameObject || _selection.Count != 1)
            _tableSelection = _tableFocus = _tableAnchor = null;
        if (_selection.Count == 1 && pick.Cell is { } cell)
        {
            _tableCellObject = _picked;
            SetTablePosition(cell, sameObject && pick.Extend);
        }
        else if (!sameObject || pick.Mode == SlidePickMode.Replace)
            _tableCellObject = null;
        UpdateStage(refreshThumbnails: false);
        if (pick.DiagramNode is { } node && _selection.Count == 1 && SelectedObject?.Group?.Diagram is not null)
        {
            if (pick.Edit && !_tools.Diagrams.IsOpen) OpenDiagram();
            if (_tools.Diagrams.IsOpen) _tools.Diagrams.Choose(node, pick.Edit);
            return;
        }
        if (pick.Edit && CanEdit && _tableTextBox is not null)
        {
            _tableTextBox.Focus();
            _tableTextBox.SelectAll();
        }
    }

    private void ToggleConnectorTool(SlideConnectorKind kind)
    {
        if (_stage is not { } stage || stage.CancelConnectorInput()) return;
        if (CanEdit && TryCommitPendingInput() && !stage.BeginConnector(kind, SelectedGroupMember))
            Report?.Invoke("当前画布无法插入连接线。");
    }

    private void CommitConnector(Slide before, Slide after, Guid? created)
    {
        if (!ReferenceEquals(CurrentSlide, before) || !TryCommitInput() || !ReferenceEquals(CurrentSlide, before) ||
            Session is not { IsReadOnly: false } session || session.Snapshot is not { Document: PresentationDocument deck } snapshot ||
            !ReferenceEquals(_document, deck)) return;
        try
        {
            var edit = new SetSlides(deck.Slides.Replace(before, after));
            if (session.Execute(EditCommand.Create(snapshot, edit, "Desktop")).Changed && created is { } id)
                Picked(this, new SlidePick(id));
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException)
        {
            Report?.Invoke(error.Message);
        }
    }

    private void TransformObjects(Slide before, Slide after)
    {
        if (ReferenceEquals(CurrentSlide, before) && TryCommitInput() && ReferenceEquals(CurrentSlide, before))
            ChangeSlide(after);
    }

    private void EditGuides(Slide source, SlideViewSettings before, SlideViewSettings after)
    {
        if (ReferenceEquals(CurrentSlide, source) && TryCommitInput() && ReferenceEquals(CurrentSlide, source) &&
            ReferenceEquals(_document?.ViewSettings ?? SlideViewSettings.Default, before))
            Execute(new SetPresentationView(after));
    }

    private void DeleteObject(object? sender, EventArgs e)
    {
        if (!CanEdit || CurrentSlide is not { } slide)
            return;
        var removing = SelectedGroupMember is { } member ? ImmutableHashSet.Create(member.Source.Id) : _selection;
        if (removing.IsEmpty) return;
        _picked = null;
        _tools.InspectorDirty = false;
        ChangeSlide(slide with { Objects = SlideObjectTree.Remove(slide.Objects, removing) });
    }

    private void ChangeShape(SlideObject value)
    {
        if (CurrentSlide is not { } slide || slide.Objects.FirstOrDefault(item => item.Id == value.Id) is not { } old)
            return;
        ChangeSlide(slide with { Objects = slide.Objects.Replace(old, DocumentOutput.FitSlideTextFrame(value)) });
    }

    private bool ChangeSlide(Slide value, ImmutableArray<RasterAsset> addAssets = default) =>
        _document is { } doc && Execute(new SetSlides(doc.Slides.SetItem(_index, value), addAssets));

    private void LoadInspector()
    {
        _updatingInspector = true;
        try
        {
            var item = SelectedObject;
            _tools.Text = item?.Group?.Name ??
                (item?.Kind is SlideObjectKind.Image or SlideObjectKind.Chart or SlideObjectKind.Media ? item.AlternateText : item?.Text ?? "");
            _tools.MorphKey = item?.MorphKey ?? "";
            var member = SelectedGroupMember;
            var geometry = item ?? member?.Projected;
            var frame = geometry is null ? null : DocumentOutput.FitSlideTextFrame(geometry).Bounds;
            _tools.Left = InspectorText(frame?.X);
            _tools.Top = InspectorText(frame?.Y);
            _tools.Width = InspectorText(frame?.Width);
            _tools.Height = InspectorText(frame?.Height);
            _tools.FontSize = InspectorText(item?.PointSize);
            _tools.Rotation = InspectorText(geometry?.Rotation);
            _tools.Notes = CurrentSlide?.Notes ?? "";
            _tools.InspectorTitle = geometry?.Connector is not null ? "连接线" : item?.Kind switch
            {
                SlideObjectKind.Image => "图片", SlideObjectKind.Text => "文本对象", SlideObjectKind.Table => "表格", SlideObjectKind.Chart => "图表",
                SlideObjectKind.Media => item?.Media?.Kind == SlideMediaKind.Audio ? "音频对象" : "视频对象",
                SlideObjectKind.Group => item.Group?.Diagram is null ? "对象组合" : "图示",
                null => member is null ? "幻灯片" : "组内对象", _ => "形状对象"
            };
            _tools.Table.Load(_selection.Count == 1 ? item : null, _tableSelection);
            _tools.Actions.Load(_document, item);
            _tools.Transitions.Load(CurrentSlide?.Transition);
            _tools.NotifyInspector();
            _tools.InspectorDirty = false;
        }
        finally { _updatingInspector = false; }
    }

    private bool ApplyInspector()
    {
        if (!CanEdit || CurrentSlide is not { } slide)
            return false;
        var updated = slide with { Notes = _tools.Notes };
        if (_tools.Transitions.Dirty)
        {
            if (!_tools.Transitions.TryBuild(out var transition))
            {
                Report?.Invoke("请输入非负整数毫秒数，自动推进延迟上限为 2 147 483 647 毫秒。");
                return false;
            }
            updated = updated with { Transition = transition };
        }
        if (SelectedObject is { } item)
        {
            var shape = item;
            if (_tools.InspectorDirty)
            {
                string? key = string.IsNullOrWhiteSpace(_tools.MorphKey) ? null : _tools.MorphKey.Trim();
                if (key is not null && !SlideMorphKeys.IsValid(key))
                {
                    Report?.Invoke("变形匹配名最多 180 个字符，请使用不含前缀感叹号的名称。");
                    return false;
                }
                double minimum = item.Group is null && item.Connector is null ? 1 : 0;
                var frame = DocumentOutput.FitSlideTextFrame(item).Bounds;
                if (!InspectorNumber(_tools.Left, frame.X, out double x) || !InspectorNumber(_tools.Top, frame.Y, out double y)
                    || !InspectorNumber(_tools.Width, frame.Width, out double w) || !InspectorNumber(_tools.Height, frame.Height, out double h)
                    || !InspectorNumber(_tools.FontSize, item.PointSize, out double size) || !InspectorNumber(_tools.Rotation, item.Rotation, out double rotation)
                    || w < minimum || w > 14_400 || h < minimum || h > 14_400 || size is < 1 or > 400)
                {
                    Report?.Invoke("请输入有效的坐标、尺寸、字号和旋转角度。");
                    return false;
                }
                shape = item with { Bounds = new(x, y, w, h), PointSize = size, Rotation = rotation % 360, MorphKey = key };
            }
            if (item.Group is { } group)
            {
                string name = _tools.Text;
                if (!SlideObjectTree.ValidName(name))
                {
                    Report?.Invoke("组合名称需要填写 1–255 个有效字符。");
                    return false;
                }
                shape = shape with { Group = group with { Name = name } };
            }
            else if (item.Kind is SlideObjectKind.Image or SlideObjectKind.Chart or SlideObjectKind.Media)
                shape = shape with { AlternateText = _tools.Text };
            else if (shape.Table is not null && _tools.Table.Dirty)
            {
                try { shape = _tools.Table.Apply(shape, item.Bounds); }
                catch (InvalidDataException error)
                {
                    Report?.Invoke(error.Message);
                    return false;
                }
            }
            else if (item.Kind != SlideObjectKind.Table && shape.RichText is null && shape.Connector is null)
                shape = shape with { Text = _tools.Text };
            if (_tools.Actions.Dirty)
            {
                if (!_tools.Actions.TryBuild(out var action))
                {
                    Report?.Invoke("请选择目标幻灯片或填写有效的放映链接地址和提示文字。");
                    return false;
                }
                shape = shape with { ClickAction = action };
            }
            updated = updated with { Objects = updated.Objects.Replace(item, DocumentOutput.FitSlideTextFrame(shape)) };
        }
        else if (_tools.InspectorDirty && SelectedGroupMember is { } member)
        {
            var layout = new SlideLayoutSelection(updated, ImmutableHashSet.Create(member.Source.Id));
            var geometry = layout.Items[0].Projected;
            var frame = geometry.Bounds;
            if (!InspectorNumber(_tools.Left, frame.X, out double x) || !InspectorNumber(_tools.Top, frame.Y, out double y) ||
                !InspectorNumber(_tools.Width, frame.Width, out double width) || !InspectorNumber(_tools.Height, frame.Height, out double height) ||
                !InspectorNumber(_tools.Rotation, geometry.Rotation, out double rotation) ||
                layout.TryApply(shape => shape with { Bounds = new(x, y, width, height), Rotation = rotation % 360 }) is not { } positioned)
            {
                Report?.Invoke("请填写所在组合可表示的位置、尺寸和旋转角度。");
                return false;
            }
            updated = positioned;
        }
        if (updated != slide && !ChangeSlide(updated))
            return false;
        _tools.InspectorDirty = false;
        _tools.Table.Dirty = false;
        _tools.Actions.Dirty = false;
        _tools.Transitions.Dirty = false;
        return true;
    }

    private static bool InspectorNumber(string value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number) && double.IsFinite(number);

    private static string InspectorText(double? value) => value?.ToString("0.##", CultureInfo.CurrentCulture) ?? "";

    private static bool InspectorNumber(string value, double original, out double number)
    {
        number = original;
        return value == InspectorText(original) || InspectorNumber(value, out number);
    }

    private void Fill(string value)
    {
        CommitPendingInput();
        if (SelectedObject is { } item)
        {
            if (item.Kind is SlideObjectKind.Image or SlideObjectKind.Table or SlideObjectKind.Chart or SlideObjectKind.Media or SlideObjectKind.Group)
                return;
            if (value == "Bold")
                ChangeShape(item with { Bold = !item.Bold });
            else
                ChangeShape(item.Kind == SlideObjectKind.Text ? item with { Color = value } : item with { Fill = value == "None" ? null : value });
        }
        else if (CurrentSlide is { } slide && value is not ("Bold" or "None"))
            ChangeSlide(slide with { Background = value });
    }

    /// <summary>True while this editor has a live slideshow or rehearsal window.</summary>
    public bool IsPresenting => _show is not null;

    /// <summary>Starts the default named show or presents the current slide in full screen.</summary>
    public void StartSlideShow() => Present(split: false);

    /// <summary>Starts the default show or presents the current slide in a resizable audience window.</summary>
    public void StartSlideShowInWindow() => Present(split: false, windowed: true);

    /// <summary>Starts the given show from its first visible entry.</summary>
    public void StartCustomSlideShow(Guid showId, bool presenterView = false) => Present(presenterView, customShowId: showId);

    private void Present(bool split, bool rehearse = false, bool windowed = false, Guid? customShowId = null)
    {
        if (_show is { } existing)
        {
            existing.Activate();
            return;
        }
        if (!TryCommitInput() || _document is not { } deck || Session is not { } session ||
            Window.GetWindow(this) is not { } owner || rehearse && session.IsReadOnly)
            return;
        try
        {
            Guid? route = rehearse ? null : customShowId ?? deck.DefaultCustomShowId;
            bool canPresent = rehearse ? deck.Slides.Any(slide => !slide.Hidden) : !PowerPointSdk.SlideShowOrder(deck, route).IsEmpty;
            if (!canPresent)
            {
                Report?.Invoke("所选放映中没有可播放的幻灯片。");
                return;
            }
            _tools.Media.Close();
            var baseline = session.Snapshot;
            var show = new SlideShowSession(owner, deck, _index, split, windowed, Report, rehearse ? ApplyRehearsal : null,
                route, CaptionProvider, CaptionTranslator);
            _show = show;
            show.Closed += ShowClosed;
            show.Show();

            string? ApplyRehearsal(ImmutableArray<SlideRehearsalUpdate> updates)
            {
                if (!ReferenceEquals(Session, session)) return "编辑器已切换文档，排练结果尚未应用。";
                try
                {
                    session.Execute(EditCommand.Create(baseline, new SetSlideRehearsal(updates), "Rehearsal"));
                    return null;
                }
                catch (EditConflictException) { return "文稿在排练时有新修改，请关闭排练后从最新版本重录。"; }
                catch (InvalidDataException error) { return error.Message; }
            }
        }
        catch (Exception error)
        {
            _show?.Dispose();
            Report?.Invoke(error.Message);
        }
    }

    private void ShowClosed(object? sender, EventArgs args)
    {
        if (sender is SlideShowSession show) show.Closed -= ShowClosed;
        _show = null;
    }

    public override void Dispose()
    {
        if (_searchPane is not null) _searchPane.PreviewKeyDown -= SearchKeyDown;
        _tools.Search.Dispose();
        _videoPane?.SetTemplateState(null);
        _tools.Video.Dispose();
        _tools.ZoomNavigation.Close();
        _show?.Dispose();
        _tools.Review.Close();
        _tools.Comments.Close(resetDraft: true);
        _tools.Animations.Close();
        _tools.Equations.Close();
        _reviewPane?.SetTemplateState(null);
        _commentsPane?.SetTemplateState(null);
        _animationPane?.SetTemplateState(null);
        _accessibilityPane?.SetTemplateState(null);
        _equationPane?.SetTemplateState(null);
        _tools.Sections.Reset();
        _tools.CustomShows.Close();
        ClearDocumentView();
        base.Dispose();
    }

    private sealed partial class PresentationTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private string _slideLabel = "", _hidden = "隐藏", _inspector = "幻灯片";
        private string _text = "", _left = "", _top = "", _width = "", _height = "", _font = "", _rotation = "", _notes = "", _morphKey = "";

        internal PresentationTools(PowerPointEditor owner)
        {
            _owner = owner;
            Transitions = new(owner);
            Table = new SlideTableTools(owner);
            Review = new SlideReviewTools(owner);
            Comments = new SlideCommentTools(owner);
            Animations = new AnimationTools(owner);
            Charts = new ChartTools(owner);
            Diagrams = new(owner);
            ReadingOrder = new ReadingOrderTools(owner);
            Sections = new(owner);
            PageSize = new(owner);
            Protection = new(owner);
            CustomShows = new(owner);
            ZoomNavigation = new(owner);
            Search = new(owner);
            Video = new(owner);
            SelectGroup = new(ChooseGroup);
            SelectSide = new(ChooseSide);
            NewCommand = new(() => owner.AddSlide(false), () => owner.CanEdit);
            DuplicateCommand = new(() => owner.AddSlide(true), () => owner.CanEdit);
            DeleteCommand = new(owner.RemoveSlide, () => owner.CanEdit && owner._document?.Slides.Length > 1);
            EarlierCommand = new(() => owner.Reorder(-1), () => owner.CanEdit && owner._index > 0);
            LaterCommand = new(() => owner.Reorder(1), () => owner.CanEdit && owner._document is { } deck && owner._index < deck.Slides.Length - 1);
            HiddenCommand = new(owner.ToggleHidden, () => owner.CanEdit);
            ObjectCommand = new(value => { if (value is string kind) owner.Insert(kind); }, _ => owner.CanEdit);
            ConnectorCommand = new(() => owner.ToggleConnectorTool((SlideConnectorKind)ConnectorKindIndex),
                () => owner.CanEdit && owner._stage is not null);
            ImageCommand = new(() => _ = owner.InsertImageAsync(), () => owner.CanEdit);
            ModelCommand = new(() => _ = owner.InsertModelAsync(), () => owner.CanEdit);
            EmbedMediaCommand = new(() => _ = owner.ChooseMediaAsync(link: false, replace: false), () => owner.CanEdit);
            LinkMediaCommand = new(() => _ = owner.ChooseMediaAsync(link: true, replace: false), () => owner.CanEdit);
            Media = new(owner);
            ToggleMediaCommand = new(owner.ToggleMediaPane, () => owner._mediaPane is not null && owner.SelectedObject?.Media is not null);
            RichText = new(owner);
            ToggleRichTextCommand = new(owner.ToggleRichTextPane, () => owner._richTextPane is not null && owner.SelectedRichTextTarget);
            Equations = new(owner);
            InsertEquationCommand = new(() => owner.ShowEquationPane(edit: false), () => owner._equationPane is not null && owner.CanEdit && owner.CurrentSlide is not null);
            EditEquationCommand = new(() => owner.ShowEquationPane(edit: true), () => owner._equationPane is not null && owner.SelectedObject?.RichText?.EquationCount > 0);
            Layout = new(owner);
            Picture = new(owner);
            Effects = new(owner);
            ToggleLayoutCommand = new(owner.ToggleLayoutPane, () => owner._layoutPane is not null && owner.CurrentSlide is not null);
            ToggleDesignCommand = new(owner.ToggleDesignPane, () => owner._layoutPane is not null && owner.CurrentSlide is not null);
            ResetCropCommand = new(owner.ResetCrop, () => owner.CanEdit && owner.SelectedObject?.Crop is not null);
            FillCommand = new(value => { if (value is string color) owner.Fill(color); }, _ => owner.CanEdit);
            ApplyCommand = new(() => owner.ApplyInspector(), () => owner.CanEdit);
            ToggleTransitionCommand = new(() =>
            {
                if (!owner.TryCommitInput()) return;
                if (Review.IsOpen) Review.Close();
                if (Comments.IsOpen) Comments.Close();
                if (Animations.IsOpen) Animations.Close();
                if (Charts.IsOpen) Charts.Close();
                ReadingOrder.Close();
                Media.Close();
                RichText.Close();
                Layout.Close();
                Transitions.Toggle();
                NotifyInspectorMode();
            });
            ToggleReviewCommand = new(() =>
            {
                if (Review.IsOpen) Review.Close();
                else if (owner.TryCommitInput())
                {
                    if (Transitions.IsOpen) Transitions.Toggle();
                    if (Comments.IsOpen) Comments.Close();
                    if (Animations.IsOpen) Animations.Close();
                    if (Charts.IsOpen) Charts.Close();
                    ReadingOrder.Close();
                    Media.Close();
                    RichText.Close();
                    Layout.Close();
                    Review.Open();
                }
                NotifyInspectorMode();
            }, () => owner.Session is not null);
            ToggleCommentsCommand = new(() =>
            {
                if (Comments.IsOpen) Comments.Close();
                else if (owner.TryCommitInput())
                {
                    if (Transitions.IsOpen) Transitions.Toggle();
                    if (Review.IsOpen) Review.Close();
                    if (Animations.IsOpen) Animations.Close();
                    if (Charts.IsOpen) Charts.Close();
                    ReadingOrder.Close();
                    Media.Close();
                    RichText.Close();
                    Layout.Close();
                    Comments.Open();
                }
                NotifyInspectorMode();
            }, () => owner.Session is not null);
            ToggleAnimationsCommand = new(() =>
            {
                if (Animations.IsOpen) Animations.Close();
                else if (owner.TryCommitInput())
                {
                    if (Transitions.IsOpen) Transitions.Toggle();
                    if (Review.IsOpen) Review.Close();
                    if (Comments.IsOpen) Comments.Close();
                    if (Charts.IsOpen) Charts.Close();
                    ReadingOrder.Close();
                    Media.Close();
                    RichText.Close();
                    Layout.Close();
                    Animations.Open();
                }
                NotifyInspectorMode();
            }, () => owner.Session is not null);
            ToggleChartsCommand = new(owner.ToggleChartPane, () => owner.SelectedObject?.Chart is not null);
            CopyChartCommand = new(() => _ = owner.TryCopyChart(), () => owner.ChartForCopy is not null);
            PasteChartCommand = new(() => _ = owner.PasteChartAsync(), () => owner.CanEdit && owner.CurrentSlide is not null);
            CopyPictureCommand = new(owner.CopyPicture, () => owner.RasterPicture is not null);
            ToggleReadingOrderCommand = new(owner.ToggleReadingOrder, () => owner._accessibilityPane is not null && owner.CurrentSlide is not null);
            DeleteObjectCommand = new(() => owner.DeleteObject(null, EventArgs.Empty),
                () => owner.CanEdit && (owner.SelectedObject is not null || owner.SelectedGroupMember is not null));
            PlayCommand = new(owner.StartSlideShow);
            PlayWindowCommand = new(owner.StartSlideShowInWindow);
            PresenterCommand = new(() => owner.Present(split: true));
            RehearseCommand = new(() => owner.Present(split: true, rehearse: true), () => owner.CanEdit);
        }

        private List<SlideThumbnail> Slides { get; } = [];
        public SectionTools Sections { get; }
        public PageSizeTools PageSize { get; }
        public ProtectionTools Protection { get; }
        public CustomShowTools CustomShows { get; }
        public ZoomTools ZoomNavigation { get; }
        public SlideTableTools Table { get; }
        public SlideActionTools Actions { get; } = new();
        public SlideTransitionTools Transitions { get; }
        public SlideReviewTools Review { get; }
        public SlideCommentTools Comments { get; }
        public AnimationTools Animations { get; }
        public ChartTools Charts { get; }
        public DiagramTools Diagrams { get; }
        public ReadingOrderTools ReadingOrder { get; }
        public MediaTools Media { get; }
        public RichTextTools RichText { get; }
        public EquationTools Equations { get; }
        public LayoutTools Layout { get; }
        public WorksCommand NewCommand { get; }
        public WorksCommand DuplicateCommand { get; }
        public WorksCommand DeleteCommand { get; }
        public WorksCommand EarlierCommand { get; }
        public WorksCommand LaterCommand { get; }
        public WorksCommand HiddenCommand { get; }
        public WorksCommand ObjectCommand { get; }
        public WorksCommand ConnectorCommand { get; }
        private int _connectorKindIndex = (int)SlideConnectorKind.OffsetElbow;
        public int ConnectorKindIndex
        {
            get => _connectorKindIndex;
            set
            {
                if (Enum.IsDefined((SlideConnectorKind)value) && Set(ref _connectorKindIndex, value))
                    _owner._stage?.CancelConnectorInput();
            }
        }
        public bool ConnectorPlacing => _owner._stage?.IsPlacingConnector == true;
        internal void NotifyConnectorMode() => Notify(nameof(ConnectorPlacing));
        public WorksCommand ImageCommand { get; }
        public WorksCommand ModelCommand { get; }
        public WorksCommand EmbedMediaCommand { get; }
        public WorksCommand LinkMediaCommand { get; }
        public WorksCommand ToggleMediaCommand { get; }
        public WorksCommand ToggleRichTextCommand { get; }
        public WorksCommand InsertEquationCommand { get; }
        public WorksCommand EditEquationCommand { get; }
        public WorksCommand ToggleLayoutCommand { get; }
        public WorksCommand ToggleDesignCommand { get; }
        public WorksCommand ResetCropCommand { get; }
        public WorksCommand FillCommand { get; }
        public WorksCommand ApplyCommand { get; }
        public WorksCommand ToggleTransitionCommand { get; }
        public WorksCommand ToggleReviewCommand { get; }
        public WorksCommand ToggleCommentsCommand { get; }
        public WorksCommand ToggleAnimationsCommand { get; }
        public WorksCommand ToggleChartsCommand { get; }
        public WorksCommand CopyChartCommand { get; }
        public WorksCommand PasteChartCommand { get; }
        public WorksCommand CopyPictureCommand { get; }
        public WorksCommand ToggleReadingOrderCommand { get; }
        public WorksCommand DeleteObjectCommand { get; }
        public WorksCommand PlayCommand { get; }
        public WorksCommand PlayWindowCommand { get; }
        public WorksCommand PresenterCommand { get; }
        public WorksCommand RehearseCommand { get; }
        public SearchTools Search { get; }
        public bool IsReadOnly => !_owner.CanEdit;
        public bool IsEditable => _owner.CanEdit;
        public bool InspectorDirty { get; set; }
        private bool OtherInspectorOpen => Review.IsOpen || Comments.IsOpen || Animations.IsOpen || Charts.IsOpen || ReadingOrder.IsOpen || Media.IsOpen || RichText.IsOpen || Layout.IsOpen;
        public Visibility EditorInspectorVisibility => UiState.Visible(!Diagrams.IsOpen && !CustomShows.IsOpen && !ZoomNavigation.IsOpen && !OtherInspectorOpen && !Equations.IsOpen);
        public double InspectorWidth => Math.Min(Math.Max(1, _surfaceWidth - 2),
            Diagrams.IsOpen || CustomShows.IsOpen || ZoomNavigation.IsOpen ? 326 : RichText.IsOpen || Layout.IsOpen || Equations.IsOpen ? 336 :
            ReadingOrder.IsOpen || Media.IsOpen || Animations.IsOpen || Comments.IsOpen ? 320 : Charts.IsOpen ? 298 : 236);
        public Visibility SelectedChartVisibility => UiState.Visible(_owner.SelectedObject?.Chart is not null);
        public Visibility SelectedDiagramVisibility => UiState.Visible(_owner.SelectedObject?.Group?.Diagram is not null);
        public Visibility SelectedMediaVisibility => UiState.Visible(_owner.SelectedObject?.Media is not null);
        public Visibility SelectedRichTextVisibility => UiState.Visible(_owner.SelectedRichTextTarget);
        public Visibility SelectedEquationVisibility => UiState.Visible(_owner.SelectedObject?.RichText?.EquationCount > 0);
        public Visibility SelectedVisualVisibility => UiState.Visible(_owner.SelectedObject?.Visual is not null);
        public Visibility SelectedPictureVisibility => UiState.Visible(_owner.RasterPicture is not null);
        public string SelectedVisualTitle => _owner.SelectedObject?.Visual?.Kind == SlideVisualKind.Model3D ? "三维模型" : "SVG 矢量图";
        public string SelectedVisualStatus => _owner._document is { } deck && _owner.SelectedObject is { Visual: not null } item
            ? PowerPointSdk.VisualDisplay(deck, item) switch
            {
                SlideVisualDisplay.Vector => "当前以矢量路径绘制。PPTX 同时保留 SVG 和兼容预览。",
                SlideVisualDisplay.Poster => item.Visual.Kind == SlideVisualKind.Model3D ? "显示静态预览，保留嵌入的 GLB 和原生视图。" : "显示兼容预览，PPTX 保留 SVG 原件。",
                _ => "已保留原始资源。此图形缺少可用的预览。"
            } : "";
        public Visibility ObjectVisibility => UiState.Visible(_owner.SelectedObject is not null);
        public Visibility ObjectGeometryVisibility => UiState.Visible(_owner.SelectedObject is not null || _owner.SelectedGroupMember is not null);
        public Visibility FillVisibility => UiState.Visible(_owner.SelectedObject is { Connector: null, Kind: not (SlideObjectKind.Image or SlideObjectKind.Table or SlideObjectKind.Chart or SlideObjectKind.Media or SlideObjectKind.Group) });
        public Visibility TypeVisibility => FillVisibility;
        public Visibility ObjectTextVisibility => UiState.Visible(_owner.SelectedObject is { Kind: not SlideObjectKind.Table, RichText: null, Connector: null });
        public PictureTools Picture { get; }
        public ShapeEffectTools Effects { get; }
        public Visibility CropVisibility => UiState.Visible(_owner.SelectedObject?.Crop is not null && !SlidePictureCrop.Supports(_owner.SelectedObject));
        public string ObjectTextLabel => _owner.SelectedObject?.Kind switch
        {
            SlideObjectKind.Group => "组合名称",
            SlideObjectKind.Image or SlideObjectKind.Chart or SlideObjectKind.Media => "替代文字",
            _ => "对象文字"
        };
        public bool ObjectTextMultiline => _owner.SelectedObject?.Group is null;
        public double ObjectTextHeight => ObjectTextMultiline ? 73 : 31;
        public string ObjectTextAutomationName => ObjectTextMultiline ? "对象文字或替代文字" : "组合名称";
        public string InspectorTitle { get => _inspector; set => Set(ref _inspector, value); }
        public string SlideLabel { get => _slideLabel; set => Set(ref _slideLabel, value); }
        public string HiddenLabel { get => _hidden; set => Set(ref _hidden, value); }
        public string Text { get => _text; set => Edit(ref _text, value); }
        public string MorphKey { get => _morphKey; set => Edit(ref _morphKey, value); }
        public string Left { get => _left; set => Edit(ref _left, value); }
        public string Top { get => _top; set => Edit(ref _top, value); }
        public string Width { get => _width; set => Edit(ref _width, value); }
        public string Height { get => _height; set => Edit(ref _height, value); }
        public string FontSize { get => _font; set => Edit(ref _font, value); }
        public string Rotation { get => _rotation; set => Edit(ref _rotation, value); }
        public string Notes { get => _notes; set => Edit(ref _notes, value); }

        private void Edit(ref string field, string value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            if (Set(ref field, value, name) && !_owner._updatingInspector)
                InspectorDirty = true;
        }

        internal void NotifyInspector()
        {
            Notify(nameof(ObjectVisibility)); Notify(nameof(ObjectGeometryVisibility)); Notify(nameof(FillVisibility)); Notify(nameof(TypeVisibility));
            Notify(nameof(CropVisibility)); Notify(nameof(ObjectTextLabel));
            Notify(nameof(ObjectTextVisibility)); Notify(nameof(ObjectTextMultiline)); Notify(nameof(ObjectTextHeight));
            Notify(nameof(ObjectTextAutomationName));
            Notify(nameof(SelectedChartVisibility));
            Notify(nameof(SelectedDiagramVisibility));
            Notify(nameof(SelectedPictureVisibility));
            Notify(nameof(SelectedMediaVisibility));
            Notify(nameof(SelectedRichTextVisibility));
            Notify(nameof(SelectedEquationVisibility));
            Notify(nameof(SelectedVisualVisibility)); Notify(nameof(SelectedVisualTitle)); Notify(nameof(SelectedVisualStatus));
        }
        internal void NotifyInspectorMode()
        {
            if (Diagrams.IsOpen && (OtherInspectorOpen || CustomShows.IsOpen || ZoomNavigation.IsOpen ||
                Transitions.IsOpen || Equations.IsOpen)) Diagrams.Close();
            if (CustomShows.IsOpen && (OtherInspectorOpen || Transitions.IsOpen || Equations.IsOpen)) CustomShows.Close();
            if (ZoomNavigation.IsOpen && (CustomShows.IsOpen || OtherInspectorOpen || Transitions.IsOpen || Equations.IsOpen)) ZoomNavigation.Close();
            if (Equations.IsOpen && (OtherInspectorOpen || Transitions.IsOpen))
            {
                Equations.Close();
                return;
            }
            UpdateInspectorSide();
            Notify(nameof(EditorInspectorVisibility));
            Notify(nameof(InspectorWidth));
        }

        internal void Requery()
        {
            Notify(nameof(IsReadOnly));
            Notify(nameof(IsEditable));
            Protection.Refresh();
            Table.Requery();
            ToggleReviewCommand.Requery();
            ToggleCommentsCommand.Requery();
            ToggleAnimationsCommand.Requery();
            RehearseCommand.Requery();
            Video.Open.Requery();
            ToggleChartsCommand.Requery();
            CopyChartCommand.Requery();
            PasteChartCommand.Requery();
            CopyPictureCommand.Requery();
            ToggleReadingOrderCommand.Requery();
            Sections.Requery();
            CustomShows.Requery();
            ZoomNavigation.Requery();
            Search.Requery();
            NotifyConnectorMode();
            foreach (var command in new[] { NewCommand, DuplicateCommand, DeleteCommand, EarlierCommand, LaterCommand, HiddenCommand, ObjectCommand,
                ConnectorCommand, ImageCommand, ModelCommand, EmbedMediaCommand, LinkMediaCommand, ToggleMediaCommand, ToggleRichTextCommand, InsertEquationCommand, EditEquationCommand,
                ToggleLayoutCommand, ToggleDesignCommand, ResetCropCommand, FillCommand, ApplyCommand, DeleteObjectCommand })
                command.Requery();
        }

        internal void ClearSlides() => Slides.Clear();

        internal void SetSlides(PresentationDocument model, int selected)
        {
            if (!Slides.Select(item => item.Slide.Id).SequenceEqual(model.Slides.Select(slide => slide.Id)))
            {
                Slides.Clear();
                for (int i = 0; i < model.Slides.Length; i++)
                {
                    var slide = model.Slides[i];
                    Slides.Add(new SlideThumbnail(slide, i + 1, model.Width, model.Height, _owner._images, model.VisualAssets, () => _owner.Select(slide.Id)));
                }
            }
            else
                for (int i = 0; i < Slides.Count; i++)
                {
                    Slides[i].Width = model.Width;
                    Slides[i].Height = model.Height;
                    Slides[i].VisualAssets = model.VisualAssets;
                    Slides[i].Slide = model.Slides[i];
                }
            Highlight(selected);
            Sections.Refresh(model, Slides);
            CustomShows.Refresh(model);
        }

        internal void Highlight(int selected)
        {
            for (int i = 0; i < Slides.Count; i++) Slides[i].IsCurrent = selected == i;
        }
    }

    private sealed class SlideThumbnail(Slide slide, int number, double width, double height, RasterImageStore images,
        IReadOnlyDictionary<Guid, SlideVisualAsset> assets, Action select) : Bindable
    {
        private bool _current;
        private double _width = width, _height = height;
        private Slide _slide = slide;
        public Slide Slide
        {
            get => _slide;
            set { if (Set(ref _slide, value)) Notify(nameof(Label)); }
        }
        public string Number => number.ToString("00", CultureInfo.InvariantCulture);
        public string Label => Slide.Label + (Slide.Hidden ? " · 隐藏" : "");
        public double Width { get => _width; set => Set(ref _width, value); }
        public double Height { get => _height; set => Set(ref _height, value); }
        public RasterImageStore Images { get; } = images;
        private IReadOnlyDictionary<Guid, SlideVisualAsset> _visualAssets = assets;
        public IReadOnlyDictionary<Guid, SlideVisualAsset> VisualAssets { get => _visualAssets; set => Set(ref _visualAssets, value); }
        public bool IsCurrent { get => _current; set => Set(ref _current, value); }
        public WorksCommand SelectCommand { get; } = new(select);
    }
}
