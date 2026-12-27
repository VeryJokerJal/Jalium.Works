using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Media.Effects;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

internal enum SlidePickMode { Replace, Add, Remove, Toggle, Preserve }
internal sealed record SlidePick(Guid? Id, SlideTableRange? Cell = null, bool Extend = false, bool Edit = false,
    SlidePickMode Mode = SlidePickMode.Replace, Guid? DiagramNode = null);

public partial class SlideStage : Control
{
    private SlideArtwork? _artwork;
    private Slide? _slide;
    private double _width = 960, _height = 540, _zoom = 1;
    private bool _readOnly;
    private Guid? _selected, _focusedLayer;
    private ImmutableHashSet<Guid> _selection = ImmutableHashSet<Guid>.Empty;
    private SlideViewSettings _view = SlideViewSettings.Default;
    private SlideTableRange? _cell;
    private SlideTableRange? _cellFocus;
    private RasterImageStore? _images;
    private IReadOnlyDictionary<Guid, SlideVisualAsset>? _visualAssets;
    private SlideLayoutSelection? _layoutSelection;
    private ObjectMoveDrag? _moveDrag;
    private (Guid Picture, double Opacity)? _pictureOpacityPreview;
    internal bool HasPendingEdit => IsDragging || IsCroppingPicture || _pictureOutline is not null || _pictureOpacityPreview is not null;
    private bool IsDragging => _moveDrag is not null || _transformDrag is not null || _guideDrag is not null ||
        _pictureCropDrag is not null || _pictureOutline?.Drag is not null || _connectorDrag is not null;

    static SlideStage() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideStage), new FrameworkPropertyMetadata(typeof(SlideStage)));

    public SlideStage() => Unloaded += (_, _) =>
    {
        StopAnimationPreview();
        CancelAnimationPathInput();
        CancelPictureCrop();
        CancelConnectorInput();
        if (IsDragging) CancelDrag();
    };

    public static readonly DependencyProperty ReadingThemeProperty = PowerPointEditor.ReadingThemeProperty.AddOwner(typeof(SlideStage),
        new PropertyMetadata(DocumentReadingTheme.Original, (owner, _) => ((SlideStage)owner).RefreshReadingEffect()));

    private static readonly DependencyPropertyKey ReadingEffectPropertyKey = DependencyProperty.RegisterReadOnly(nameof(ReadingEffect),
        typeof(Effect), typeof(SlideStage), new PropertyMetadata(null));
    public static readonly DependencyProperty ReadingEffectProperty = ReadingEffectPropertyKey.DependencyProperty;

    /// <summary>The display palette for the slide artwork.</summary>
    public DocumentReadingTheme ReadingTheme
    {
        get => (DocumentReadingTheme)GetValue(ReadingThemeProperty)!;
        set => SetValue(ReadingThemeProperty, value);
    }

    /// <summary>The current effect applied by the slide stage template.</summary>
    public Effect? ReadingEffect => (Effect?)GetValue(ReadingEffectProperty);

    private string? _readingBackground;

    private void RefreshReadingEffect()
    {
        Color? paper = _readingBackground is { } background ? UiState.Brush(background).Color : null;
        SetValue(ReadingEffectPropertyKey, DocumentReadingEffectConverter.ForPage(ReadingTheme, paper));
    }

    internal event EventHandler<SlidePick>? SelectionChanged;
    internal event EventHandler? RemoveRequested;
    internal event EventHandler? ClearCellRequested;
    internal event EventHandler? PasteRequested;
    internal event EventHandler? CopyPictureRequested;
    internal Func<bool>? CopyObjectRequested { get; set; }

    internal (double X, double Y)? ImageDropPosition(DragEventArgs e)
    {
        if (_artwork is not { } artwork) return null;
        var point = WorksClipboardHost.DropPoint(e, artwork);
        var frame = artwork.Frame();
        if (!frame.Bounds.Contains(point)) return null;
        var local = frame.DocumentPoint(point);
        return (local.X, local.Y);
    }

    internal double Zoom
    {
        get => _zoom;
        set
        {
            if (_zoom == value) return;
            CancelAnimationPathInput();
            CancelConnectorInput();
            if (IsDragging) CancelDrag();
            _zoom = value;
            DrawScene();
        }
    }

    public override void OnApplyTemplate()
    {
        StopMorphPreview();
        StopAnimationPreview();
        CancelAnimationPathInput();
        CancelPictureCrop();
        CancelConnectorInput();
        if (IsDragging) CancelDrag();
        if (_artwork is not null) _artwork.SizeChanged -= ViewportChanged;
        if (_transformLayer is not null) _transformLayer.SizeChanged -= ViewportChanged;
        if (_guideLayer is not null) _guideLayer.SizeChanged -= ViewportChanged;
        base.OnApplyTemplate();
        _artwork = GetTemplateChild("PART_SlideArtwork") as SlideArtwork;
        BindTransformParts();
        BindConnectorParts();
        BindPictureOutlineParts();
        BindGuideParts();
        if (_artwork is not null) _artwork.SizeChanged += ViewportChanged;
        if (_transformLayer is not null) _transformLayer.SizeChanged += ViewportChanged;
        if (_guideLayer is not null) _guideLayer.SizeChanged += ViewportChanged;
        DrawScene();
    }

    internal void SetScene(Slide slide, double width, double height, Guid? selected, ImmutableHashSet<Guid> selection,
        SlideTableRange? cell, SlideTableRange? focus, bool readOnly, RasterImageStore images, SlideViewSettings view,
        IReadOnlyDictionary<Guid, SlideVisualAsset>? visualAssets = null, SlideObjectLocation? focusedLayer = null)
    {
        var previousSlide = _slide;
        if (!ReferenceEquals(previousSlide, slide))
        {
            StopMorphPreview();
            StopAnimationPreview();
            CancelAnimationPathInput();
        }
        var previousSelection = _selected;
        var previousSet = _selection;
        var layerId = focusedLayer?.Source.Id;
        bool changedSelection = !ReferenceEquals(_slide, slide) || !_selection.SetEquals(selection) || _focusedLayer != layerId;
        if (changedSelection || readOnly || _width != width || _height != height || _view != view)
        {
            CancelPictureCrop();
            CancelConnectorInput();
            if (IsDragging) CancelDrag();
        }
        _slide = slide; _width = width; _height = height; _selected = selected; _readOnly = readOnly;
        _selection = selection;
        _focusedLayer = layerId;
        if (changedSelection)
        {
            var layoutIds = focusedLayer is { Parent: not null, IsVisible: true, CanTransform: true } member
                ? ImmutableHashSet.Create(member.Source.Id) : selection;
            _layoutSelection = layoutIds.IsEmpty ? null : new(slide, layoutIds);
        }
        _view = view;
        if (previousSlide?.Id != slide.Id || ActiveGuide() is null) _activeGuideId = null;
        _cell = cell;
        _cellFocus = focus;
        _images = images;
        _visualAssets = visualAssets;
        DrawScene();
        UpdateAutomation(previousSlide, previousSelection, previousSet);
    }

    internal void ClearScene()
    {
        var previousSlide = _slide;
        var previousSelection = _selected;
        var previousSet = _selection;
        StopMorphPreview();
        StopAnimationPreview();
        CancelAnimationPathInput();
        CancelPictureCrop();
        CancelConnectorInput();
        if (IsDragging) CancelDrag();

        _slide = null;
        _images = null;
        _visualAssets = null;
        _selected = _focusedLayer = _diagramNode = _activeGuideId = null;
        _selection = ImmutableHashSet<Guid>.Empty;
        _layoutSelection = null;
        _cell = _cellFocus = null;
        _pictureOpacityPreview = null;
        _view = SlideViewSettings.Default;
        _readOnly = true;
        DrawScene();
        UpdateAutomation(previousSlide, previousSelection, previousSet);
    }

    private Guid? _diagramNode;

    internal void FocusDiagramNode(Guid? value)
    {
        _diagramNode = value;
        if (_artwork is null || _artwork.FocusedLayer == (_focusedLayer ?? value)) return;
        _artwork.FocusedLayer = _focusedLayer ?? value;
        _artwork.InvalidateVisual();
    }

    private void DrawScene()
    {
        if (_artwork is null)
            return;
        var scene = _connectorPreview ?? _objectPreview?.Slide ?? _slide;
        _artwork.Scene = scene;
        _artwork.FocusedLayer = _focusedLayer ?? _diagramNode;
        if (!string.Equals(_readingBackground, scene?.Background, StringComparison.OrdinalIgnoreCase))
        {
            _readingBackground = scene?.Background;
            RefreshReadingEffect();
        }
        _artwork.SceneWidth = _width;
        _artwork.SceneHeight = _height;
        _artwork.Zoom = Zoom;
        _artwork.Images = _images;
        _artwork.VisualAssets = _visualAssets;
        _artwork.CropSource = _pictureCrop?.Crop.Source;
        _artwork.CropDraft = PictureCropPreview;
        _artwork.PictureOpacityPreview = _pictureOpacityPreview;
        _artwork.SelectedObject = _selected;
        _artwork.SelectedObjects = _selection;
        _artwork.SelectedCells = _cell;
        _artwork.EditingView = _view;
        _artwork.PreviewTransform = _objectPreview?.Guides;
        RefreshGuideOverlay();
        RefreshTransformHandles();
        RefreshConnectorOverlay();
        RefreshPictureOutlineOverlay();
        DrawAnimationPathGuide();
        _artwork.InvalidateVisual();
    }

    internal void PreviewPictureOpacity((Guid Picture, double Opacity)? preview)
    {
        if (_pictureOpacityPreview == preview) return;
        _pictureOpacityPreview = preview;
        if (_artwork is null) return;
        _artwork.PictureOpacityPreview = preview;
        _artwork.InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled || _slide is null || _artwork is null)
            return;
        StopMorphPreview();
        StopAnimationPreview();
        var point = e.GetPosition(_artwork);
        if (PressConnector(point, e) || BeginAnimationPathInput(point) ||
            StartPictureOutlinePoint(point, e.ClickCount) || StartPictureCropGrip(point, e.ClickCount))
        {
            e.Handled = true;
            return;
        }
        bool ruler = _view.ShowRulers && (point.X < SlideArtwork.RulerDepth || point.Y < SlideArtwork.RulerDepth);
        if ((!ruler && StartTransform(point, e.ClickCount)) || StartGuide(point, e))
        {
            e.Handled = true;
            return;
        }
        if (ruler) return;
        var frame = _artwork.Frame();
        Focus();
        SelectGuide(null);
        if (frame.Scale > 0 && frame.Bounds.Contains(point))
        {
            var local = frame.DocumentPoint(point);
            bool toggle = (e.KeyboardModifiers & ModifierKeys.Control) != 0;
            var hit = SlideActionHitTest.Find(_slide, local.X, local.Y, 5 / frame.Scale, boundsForRoot: true);
            var selected = hit?.Root;
            Guid? diagramNode = !toggle && hit is { Root.Group.Diagram: { } model } nodeHit &&
                model.Links.Any(link => link.ShapeId == nodeHit.Object.Id) ? nodeHit.Object.Id : null;
            if (!toggle && diagramNode is null && hit is { } layer && layer.Root.Id != layer.Object.Id)
            {
                if (_layoutSelection?.Items is [{ Location.Parent: not null } member] &&
                    (member.Projected.Id == layer.Object.Id || member.Projected.Group is { } group &&
                        SlideObjectTree.All(group.Children).Any(child => child.Id == layer.Object.Id)))
                    selected = member.Projected;
                else if (e.ClickCount > 1)
                    selected = layer.Object;
            }
            var target = selected is null ? local : Unrotate(selected, local);
            bool preserve = !toggle && selected is not null && _selection.Count > 1 && _selection.Contains(selected.Id);
            var table = selected?.Id == hit?.Root.Id ? selected?.Table : null;
            double border = 5 / frame.Scale;
            bool tableEdge = selected is not null && Math.Min(Math.Min(target.X - selected.Bounds.X, selected.Bounds.X + selected.Bounds.Width - target.X),
                Math.Min(target.Y - selected.Bounds.Y, selected.Bounds.Y + selected.Bounds.Height - target.Y)) < border;
            SlideTableRange? cell = toggle || preserve || tableEdge && e.ClickCount == 1
                ? null : table?.Layout(selected!.Bounds).FirstOrDefault(entry => AsRect(entry.Bounds).Contains(target))?.Range;
            var mode = toggle ? SlidePickMode.Toggle : preserve ? SlidePickMode.Preserve : SlidePickMode.Replace;
            SelectionChanged?.Invoke(this, new SlidePick(selected?.Id, cell, (e.KeyboardModifiers & ModifierKeys.Shift) != 0,
                e.ClickCount > 1, mode, diagramNode));
            if (diagramNode.HasValue && e.ClickCount > 1)
            {
                e.Handled = true;
                return;
            }
            if (selected is not null && _layoutSelection is { } selection && selection.Items.Any(item => item.Projected.Id == selected.Id) &&
                !_readOnly && !toggle && selection.Items is not [{ Projected.Connector: { Start: not null, End: not null } }] &&
                (table is null || preserve || tableEdge || (e.KeyboardModifiers & ModifierKeys.Alt) != 0) && CaptureMouse())
                _moveDrag = new(selection, Snap(selection, frame.Scale), point);
        }
        else
            SelectionChanged?.Invoke(this, new SlidePick(null));
        e.Handled = true;
    }

    private static Rect AsRect(LogicalBounds bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);

    private static Point Unrotate(SlideObject item, Point point)
    {
        var bounds = item.Bounds;
        if (item.Rotation != 0)
        {
            double angle = -item.Rotation * Math.PI / 180;
            double cx = bounds.X + bounds.Width / 2, cy = bounds.Y + bounds.Height / 2;
            double x = point.X - cx, y = point.Y - cy;
            return new Point(x * Math.Cos(angle) - y * Math.Sin(angle) + cx, x * Math.Sin(angle) + y * Math.Cos(angle) + cy);
        }
        return point;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_artwork is { } artwork && MoveConnector(e.GetPosition(artwork), e.KeyboardModifiers))
        {
            e.Handled = true;
            return;
        }
        if (_animationPathDrag is not null && _artwork is not null)
        {
            MoveAnimationPathInput(e.GetPosition(_artwork));
            e.Handled = true;
            return;
        }
        if (IsDrawingPictureOutline && _artwork is not null)
        {
            MovePictureOutlinePointer(e.GetPosition(_artwork));
            e.Handled = true;
            return;
        }
        if (_pictureCropDrag is not null && IsMouseCaptured && _artwork is not null)
        {
            DragPictureCrop(e.GetPosition(_artwork));
            e.Handled = true;
            return;
        }
        if (_guideDrag is not null && IsMouseCaptured && _artwork is not null)
        {
            UpdateGuide(e.GetPosition(_artwork), e.KeyboardModifiers);
            e.Handled = true;
            return;
        }
        if (_transformDrag is not null && IsMouseCaptured && _artwork is not null)
        {
            UpdateTransform(e.GetPosition(_artwork), e.KeyboardModifiers);
            e.Handled = true;
            return;
        }
        if (_moveDrag is null || _artwork is null || !IsMouseCaptured)
            return;
        UpdateMove(e.GetPosition(_artwork), e.KeyboardModifiers);
        e.Handled = true;
    }

    private void UpdateMove(Point pointer, ModifierKeys modifiers)
    {
        if (_moveDrag is not { } drag || _artwork?.Frame() is not { Scale: > 0 } view) return;
        drag.Pointer = pointer;
        var delta = pointer - drag.Start;
        _objectPreview = null;
        if (delta.X * delta.X + delta.Y * delta.Y >= 9)
        {
            var movement = drag.Snap.Resolve(delta.X / view.Scale, delta.Y / view.Scale, (modifiers & ModifierKeys.Alt) != 0);
            var moved = SlideObjectLayout.TryTranslate(drag.Selection, movement);
            if (moved is not null && !ReferenceEquals(moved, drag.Selection.Slide))
            {
                var frame = drag.Frame;
                _objectPreview = new(SlideConnectorGeometry.ReconcileSlide(drag.Selection.Slide, moved),
                    frame with { Bounds = frame.Bounds with { X = frame.Bounds.X + movement.X, Y = frame.Bounds.Y + movement.Y } },
                    movement);
            }
        }
        DrawScene();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_artwork is { } artwork && ReleaseConnector(e.GetPosition(artwork), e.KeyboardModifiers))
        {
            e.Handled = true;
            return;
        }
        if (_animationPathDrag is not null && _artwork is not null)
        {
            FinishAnimationPathInput(e.GetPosition(_artwork));
            e.Handled = true;
            return;
        }
        if (IsDrawingPictureOutline && _artwork is not null)
        {
            EndPictureOutlineDrag(e.GetPosition(_artwork));
            e.Handled = true;
            return;
        }
        if (_pictureCropDrag is not null && _artwork is not null)
        {
            DragPictureCrop(e.GetPosition(_artwork));
            EndPictureCropDrag();
            e.Handled = true;
            return;
        }
        if (_guideDrag is { } guide && _artwork is not null)
        {
            UpdateGuide(e.GetPosition(_artwork), e.KeyboardModifiers);
            if (ReferenceEquals(_guideDrag, guide)) CompleteGuide(guide);
            e.Handled = true;
            return;
        }
        if (_transformDrag is { } drag && _artwork is not null)
        {
            UpdateTransform(e.GetPosition(_artwork), e.KeyboardModifiers);
            var updated = _objectPreview?.Slide;
            CancelDrag();
            if (updated is not null && !ReferenceEquals(updated, drag.Original))
                TransformCompleted?.Invoke(drag.Original, updated);
            e.Handled = true;
            return;
        }
        if (_moveDrag is not { } move || _artwork is null) return;
        UpdateMove(e.GetPosition(_artwork), e.KeyboardModifiers);
        var moved = _objectPreview?.Slide;
        CancelDrag();
        if (moved is not null) TransformCompleted?.Invoke(move.Selection.Slide, moved);
        e.Handled = true;
    }

    private void CancelDrag()
    {
        if (_connectorDrag is not null) CancelConnectorInput();
        bool cropped = CancelPictureOutlineDrag() || _pictureCropDrag is not null && _pictureCrop is not null;
        if (_pictureCropDrag is { } cropDrag && _pictureCrop is { } crop) crop.Draft = cropDrag.Before;
        _pictureCropDrag = null;
        _moveDrag = null;
        _transformDrag = null;
        _objectPreview = null;
        _guideDrag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        DrawScene();
        if (cropped) PictureCropChanged?.Invoke();
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        CancelAnimationPathInput();
        if (IsDragging)
            CancelDrag();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ClearConnectorHover();
        if (_pictureOutline is not { Hover: not null } edit) return;
        edit.Hover = null;
        RefreshPictureOutlineOverlay();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
            return;
        if (e.Key == Key.Escape && (CancelConnectorInput() || CancelAnimationPathInput()))
        {
            e.Handled = true;
            return;
        }
        if (_stopAnimationPreview is not null)
        {
            StopAnimationPreview();
            if (e.Key == Key.Escape) { e.Handled = true; return; }
        }
        if (IsCroppingPicture)
        {
            if (e.Key == Key.Escape)
            {
                if (!CancelPictureOutline()) CancelPictureCrop();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                if (IsDrawingPictureOutline) FinishPictureOutline();
                else CommitPictureCrop();
                e.Handled = true;
            }
            else if (IsDrawingPictureOutline && e.Key == Key.Back)
            {
                RemoveLastPictureOutlineVertex();
                e.Handled = true;
            }
            return;
        }
        if (_transformDrag is { } drag)
        {
            if (e.Key == Key.Escape) CancelDrag();
            else UpdateTransform(drag.Pointer, e.KeyboardModifiers);
            e.Handled = true;
            return;
        }
        if (_moveDrag is { } move)
        {
            if (e.Key == Key.Escape) CancelDrag();
            else UpdateMove(move.Pointer, e.KeyboardModifiers);
            e.Handled = true;
            return;
        }
        if (IsMorphPreviewRunning)
        {
            StopMorphPreview();
            if (e.Key == Key.Escape) { e.Handled = true; return; }
        }
        if (HandleGuideKey(e)) { e.Handled = true; return; }
        if (!_readOnly && e.Key == Key.V && e.KeyboardModifiers == ModifierKeys.Control && PasteRequested is { } paste)
        {
            paste(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }
        if (IsKeyboardFocused && e.Key == Key.C && e.KeyboardModifiers == ModifierKeys.Control &&
            CopyObjectRequested?.Invoke() == true)
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && e.KeyboardModifiers == ModifierKeys.None && _cell is not null && _selected is { } selectedTable)
        {
            SelectionChanged?.Invoke(this, new SlidePick(selectedTable));
            e.Handled = true;
            return;
        }
        if (e.Key == Key.C && e.KeyboardModifiers == ModifierKeys.Control && _selected is { } selectedPicture &&
            _slide?.Objects.Any(item => item.Id == selectedPicture && item is { Kind: SlideObjectKind.Image, Visual: null, AssetId: not null }) == true &&
            CopyPictureRequested is { } copy)
        {
            copy(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Left or Key.Right && (e.KeyboardModifiers & ModifierKeys.Alt) != 0)
        {
            e.Handled = NavigateReadingOrder(e.Key == Key.Left ? -1 : 1);
            return;
        }
        if (_cellFocus is { } cell && _selected is { } tableId && _slide?.Objects.FirstOrDefault(shape => shape.Id == tableId)?.Table is { } table
            && (e.KeyboardModifiers & (ModifierKeys.Alt | ModifierKeys.Control)) == 0)
        {
            var active = table.ResolveCell(cell.Top, cell.Left);
            var target = e.Key switch
            {
                Key.Left => (active.Top, active.Left - 1), Key.Right => (active.Top, active.Right + 1),
                Key.Up => (active.Top - 1, active.Left), Key.Down => (active.Bottom + 1, active.Left),
                _ => (-1, -1)
            };
            if (target.Item1 >= 0 && target.Item1 < table.RowCount && target.Item2 >= 0 && target.Item2 < table.ColumnCount)
                SelectionChanged?.Invoke(this, new SlidePick(tableId, table.ResolveCell(target.Item1, target.Item2), (Keyboard.Modifiers & ModifierKeys.Shift) != 0));
            else if (e.Key == Key.F2 && !_readOnly)
                SelectionChanged?.Invoke(this, new SlidePick(tableId, cell, Edit: true));
            else if (e.Key == Key.Delete && !_readOnly)
                ClearCellRequested?.Invoke(this, EventArgs.Empty);
            else if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down))
                return;
            e.Handled = true;
            return;
        }
        if (_readOnly)
            return;
        if (e.Key == Key.Delete)
            RemoveRequested?.Invoke(this, EventArgs.Empty);
        else if (_layoutSelection is not null && _artwork is not null)
        {
            var (horizontal, vertical) = e.Key switch
            {
                Key.Left => (-1, 0), Key.Right => (1, 0), Key.Up => (0, -1), Key.Down => (0, 1), _ => (0, 0)
            };
            if (horizontal == 0 && vertical == 0) return;
            if (CommitCanvasInput?.Invoke() == false || _layoutSelection is not { } selection) return;
            var plan = Snap(selection, _artwork.Frame().Scale).Nudge(horizontal, vertical, (e.KeyboardModifiers & ModifierKeys.Shift) != 0,
                (e.KeyboardModifiers & ModifierKeys.Control) != 0);
            if (SlideObjectLayout.TryTranslate(selection, plan) is { } moved && !ReferenceEquals(moved, selection.Slide))
                TransformCompleted?.Invoke(selection.Slide, moved);
        }
        else return;
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_guideDrag is { } guide)
        {
            UpdateGuide(guide.Pointer, e.KeyboardModifiers);
            e.Handled = true;
        }
        else if (_transformDrag is { } drag)
        {
            UpdateTransform(drag.Pointer, e.KeyboardModifiers);
            e.Handled = true;
        }
        else if (_moveDrag is { } move)
        {
            UpdateMove(move.Pointer, e.KeyboardModifiers);
            e.Handled = true;
        }
    }

    private SlideSnapLayout Snap(SlideLayoutSelection selection, double scale) => new(selection,
        _view, _width, _height, SnapTolerance(scale));

    private static double SnapTolerance(double scale) => Math.Clamp(6 / Math.Max(.01, scale), .125, 24);

    private sealed class ObjectMoveDrag(SlideLayoutSelection selection, SlideSnapLayout snap, Point start)
    {
        internal SlideLayoutSelection Selection { get; } = selection;
        internal SlideSnapLayout Snap { get; } = snap;
        internal Point Start { get; } = start;
        internal Point Pointer { get; set; } = start;
        internal SlideTransformFrame Frame { get; } = SlideSelectionTransform.Measure(selection);
    }
}

internal readonly record struct SlideMotion(Slide Outgoing, ImmutableDictionary<Guid, double> OutgoingOpacity, Guid Incoming,
    SlideTransition Transition, double Progress, SlideMorphFrame? Morph = null, SlideZoomFrame? Zoom = null,
    ImmutableDictionary<Guid, SlideAnimationTransform>? OutgoingTransforms = null,
    ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? OutgoingParts = null);
internal readonly record struct SlideActionInvocation(SlideAction Action, LogicalBounds Bounds, double Rotation);
internal readonly record struct SlideObjectFrame(Guid SlideId, ImmutableDictionary<Guid, double> Opacities,
    ImmutableDictionary<Guid, SlideAnimationTransform> Transforms,
    ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>> Parts);

/// <summary>Presentation drawing primitive shared by thumbnails, the edit stage and playback.</summary>
public sealed partial class SlideArtwork : FrameworkElement
{
    private (Guid Slide, Guid? Object, Point Point)? _pressedAction;
    private SlideMotion? _motion;
    private SlideObjectFrame? _objects;
    private readonly Dictionary<string, Brush> _colors = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Brush DefaultPaper = UiState.Brush("#FFFFFF");
    private static readonly Brush DefaultInk = UiState.Brush("#172922");
    private static readonly Brush Shadow = new SolidColorBrush(Color.FromArgb(28, 16, 39, 29));

    public static readonly DependencyProperty SceneProperty = VisualProperty(nameof(Scene), typeof(Slide), null);
    public static readonly DependencyProperty SceneWidthProperty = VisualProperty(nameof(SceneWidth), typeof(double), 960d);
    public static readonly DependencyProperty SceneHeightProperty = VisualProperty(nameof(SceneHeight), typeof(double), 540d);
    public static readonly DependencyProperty ZoomProperty = VisualProperty(nameof(Zoom), typeof(double), 1d);
    public static readonly DependencyProperty InsetProperty = VisualProperty(nameof(Inset), typeof(double), 0d);
    public static readonly DependencyProperty ImagesProperty = VisualProperty(nameof(Images), typeof(RasterImageStore), null);
    public static readonly DependencyProperty SelectionBrushProperty = VisualProperty(nameof(SelectionBrush), typeof(Brush), UiState.Brush("#348963"));
    private static DependencyProperty VisualProperty(string name, Type type, object? value)
        => DependencyProperty.Register(name, type, typeof(SlideArtwork), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    public Slide? Scene { get => (Slide?)GetValue(SceneProperty); set => SetValue(SceneProperty, value); }
    public double SceneWidth { get => (double)GetValue(SceneWidthProperty)!; set => SetValue(SceneWidthProperty, value); }
    public double SceneHeight { get => (double)GetValue(SceneHeightProperty)!; set => SetValue(SceneHeightProperty, value); }
    public double Zoom { get => (double)GetValue(ZoomProperty)!; set => SetValue(ZoomProperty, value); }
    public double Inset { get => (double)GetValue(InsetProperty)!; set => SetValue(InsetProperty, value); }
    public RasterImageStore? Images { get => (RasterImageStore?)GetValue(ImagesProperty); set => SetValue(ImagesProperty, value); }
    public Brush SelectionBrush { get => (Brush)GetValue(SelectionBrushProperty)!; set => SetValue(SelectionBrushProperty, value); }
    internal Guid? SelectedObject { get; set; }
    internal Guid? FocusedLayer { get; set; }
    internal ImmutableHashSet<Guid> SelectedObjects { get; set; } = ImmutableHashSet<Guid>.Empty;
    internal SlideTableRange? SelectedCells { get; set; }
    internal SlideViewSettings? EditingView { get; set; }
    internal SlideTranslation? PreviewTransform { get; set; }
    internal SlideObject? CropSource { get; set; }
    internal SlideObject? CropDraft { get; set; }
    internal (Guid Picture, double Opacity)? PictureOpacityPreview { get; set; }
    internal Func<Guid, bool>? IsAnimationTrigger { get; set; }
    internal event EventHandler<Guid>? AnimationTriggered;
    internal event EventHandler<SlideActionInvocation>? ActionInvoked;
    internal event EventHandler<SlideMedia>? MediaInvoked;
    internal event EventHandler? AdvanceInvoked;

    internal void ShowMotion(SlideMotion? motion)
    {
        if (_motion == motion) return;
        _motion = motion;
        if (motion is not null)
        {
            CancelActionPress();
            Cursor = null;
        }
        InvalidateVisual();
    }

    internal void ShowObjects(SlideObjectFrame? objects)
    {
        if (_objects == objects) return;
        _objects = objects;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonDown(args);
        if (args.Handled || (AnimationTriggered is null && ActionInvoked is null && MediaInvoked is null && AdvanceInvoked is null) || _motion is not null ||
            Scene is not { } slide || args.ClickCount > 1) return;
        var point = args.GetPosition(this);
        if (!Frame().Bounds.Contains(point) || !CaptureMouse()) return;
        var target = InteractionAt(point);
        _pressedAction = (slide.Id, InvokableId(target), point);
        args.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        if ((AnimationTriggered is null && ActionInvoked is null && MediaInvoked is null) || _motion is not null) return;
        var point = args.GetPosition(this);
        if (_pressedAction is { } press && (Math.Abs(press.Point.X - point.X) > 5 || Math.Abs(press.Point.Y - point.Y) > 5))
            CancelActionPress();
        Cursor = InvokableId(InteractionAt(point)) is not null ? Cursors.Hand : null;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonUp(args);
        if (_pressedAction is not { } press) return;
        CancelActionPress();
        var point = args.GetPosition(this);
        if (!args.Handled && _motion is null && Scene?.Id == press.Slide && Frame().Bounds.Contains(point) &&
            Math.Abs(press.Point.X - point.X) <= 5 && Math.Abs(press.Point.Y - point.Y) <= 5)
        {
            var target = InteractionAt(point);
            if (target?.AnimationTrigger is { } trigger && AnimationTriggered is not null)
            {
                if (trigger == press.Object) AnimationTriggered.Invoke(this, trigger);
            }
            else if (InvokableId(target) == press.Object)
            {
                var item = target?.Action ?? target?.Object;
                if (item is { ClickAction: { } action } && ActionInvoked is not null)
                    ActionInvoked.Invoke(this, new(action, item.Bounds, item.Rotation));
                else if (item?.Media is { } media && MediaInvoked is not null)
                    MediaInvoked.Invoke(this, media);
                else if (press.Object is null)
                    AdvanceInvoked?.Invoke(this, EventArgs.Empty);
            }
        }
        args.Handled = true;
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        _pressedAction = null;
    }

    internal void CancelActionPress()
    {
        if (_pressedAction is null) return;
        _pressedAction = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private SlideActionHitTest.Hit? InteractionAt(Point point)
    {
        if (Scene is not { } scene || Frame() is not { Scale: > 0 } frame || !frame.Bounds.Contains(point)) return null;
        var local = frame.DocumentPoint(point);
        if (_objects is { } objects && objects.SlideId == scene.Id)
            return SlideActionHitTest.Find(scene, local.X, local.Y, 5 / frame.Scale,
                id => objects.Opacities.GetValueOrDefault(id, 1) > 0, transforms: objects.Transforms, isAnimationTrigger: IsAnimationTrigger);
        return SlideActionHitTest.Find(scene, local.X, local.Y, 5 / frame.Scale, isAnimationTrigger: IsAnimationTrigger);
    }

    private Guid? InvokableId(SlideActionHitTest.Hit? hit)
    {
        if (hit?.AnimationTrigger is { } trigger && AnimationTriggered is not null) return trigger;
        var item = hit?.Action ?? hit?.Object;
        return item?.ClickAction is not null && ActionInvoked is not null || item?.Media is not null && MediaInvoked is not null
            ? item.Id : null;
    }

    internal (Rect Bounds, double Scale) Frame()
    {
        double fit = Math.Min(Math.Max(0, ActualWidth - Inset * 2) / SceneWidth, Math.Max(0, ActualHeight - Inset * 2) / SceneHeight);
        double scale = Math.Max(0, fit * Zoom);
        double width = SceneWidth * scale, height = SceneHeight * scale;
        return (new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height), scale);
    }

    protected override void OnRender(DrawingContext context)
    {
        if (Scene is not { } slide || Frame() is not { Scale: > 0 } frame)
            return;
        var area = frame.Bounds;
        double scale = frame.Scale;
        context.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
        if (Inset > 0)
            context.DrawRectangle(Shadow, null, new Rect(area.X + 1, area.Y + 4, area.Width, area.Height));
        context.PushClip(new RectangleGeometry(area));
        if (_motion is { } motion && motion.Incoming == slide.Id)
            DrawMotion(context, slide, area, scale, motion);
        else
            DrawSlide(context, slide, area, scale);
        DrawPresence(context, slide, area, scale);
        DrawPathGuide(context, area, scale);
        context.Pop();
        if (EditingView?.ShowRulers == true) DrawRulers(context, area, scale);
        context.Pop();
    }

    private void DrawMotion(DrawingContext context, Slide slide, Rect area, double scale, SlideMotion motion)
    {
        if (motion.Zoom is { } zoom)
        {
            DrawZoomMotion(context, slide, area, scale, motion, zoom);
            return;
        }

        double progress = motion.Progress;
        switch (motion.Transition.Kind)
        {
            case SlideTransitionKind.Morph when motion.Morph is { } morph:
                DrawMorph(context, area, scale, morph, motion.Outgoing.InheritedArtwork, slide.InheritedArtwork);
                break;
            case SlideTransitionKind.Push:
                var movement = motion.Transition.Direction switch
                {
                    SlideTransitionDirection.Right => new Vector(area.Width, 0),
                    SlideTransitionDirection.Up => new Vector(0, -area.Height),
                    SlideTransitionDirection.Down => new Vector(0, area.Height),
                    _ => new Vector(-area.Width, 0)
                };
                DrawSlide(context, motion.Outgoing, Shift(progress), scale, motion.OutgoingOpacity, motion.OutgoingTransforms, motion.OutgoingParts);
                DrawSlide(context, slide, Shift(progress - 1), scale);

                Rect Shift(double step) => new(area.X + movement.X * step, area.Y + movement.Y * step, area.Width, area.Height);
                break;
            case SlideTransitionKind.Wipe:
                DrawSlide(context, motion.Outgoing, area, scale, motion.OutgoingOpacity, motion.OutgoingTransforms, motion.OutgoingParts);
                var reveal = motion.Transition.Direction switch
                {
                    SlideTransitionDirection.Right => new Rect(area.Left, area.Top, area.Width * progress, area.Height),
                    SlideTransitionDirection.Up => new Rect(area.Left, area.Bottom - area.Height * progress, area.Width, area.Height * progress),
                    SlideTransitionDirection.Down => new Rect(area.Left, area.Top, area.Width, area.Height * progress),
                    _ => new Rect(area.Right - area.Width * progress, area.Top, area.Width * progress, area.Height)
                };
                context.PushClip(new RectangleGeometry(reveal));
                DrawSlide(context, slide, area, scale);
                context.Pop();
                break;
            case SlideTransitionKind.FadeThroughBlack:
                if (progress < .5) DrawSlide(context, motion.Outgoing, area, scale, motion.OutgoingOpacity, motion.OutgoingTransforms, motion.OutgoingParts);
                else DrawSlide(context, slide, area, scale);
                byte alpha = (byte)Math.Round((1 - Math.Abs(progress * 2 - 1)) * 255);
                context.DrawRectangle(new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0)), null, area);
                break;
            default:
                DrawSlide(context, motion.Outgoing, area, scale, motion.OutgoingOpacity, motion.OutgoingTransforms, motion.OutgoingParts);
                context.PushOpacity(progress);
                DrawSlide(context, slide, area, scale);
                context.Pop();
                break;
        }
    }

    private void DrawZoomMotion(DrawingContext context, Slide slide, Rect area, double scale, SlideMotion motion, SlideZoomFrame frame)
    {
        bool returning = frame.Travel.Returning;
        DrawSlide(context, returning ? slide : motion.Outgoing, area, scale, returning ? null : motion.OutgoingOpacity,
            returning ? null : motion.OutgoingTransforms, returning ? null : motion.OutgoingParts);
        var card = frame.Travel.Origin.Bounds;
        double amount = frame.Amount;
        double x = area.X + card.X * scale * (1 - amount);
        double y = area.Y + card.Y * scale * (1 - amount);
        double width = card.Width * scale * (1 - amount) + area.Width * amount;
        double height = card.Height * scale * (1 - amount) + area.Height * amount;
        context.PushOpacity(Math.Min(1, amount * 6));
        context.PushTransform(new RotateTransform(frame.Travel.Origin.Rotation * (1 - amount), x + width / 2, y + height / 2));
        context.PushTransform(new TranslateTransform(x, y));
        context.PushTransform(new ScaleTransform(width / area.Width, height / area.Height));
        DrawSlide(context, returning ? motion.Outgoing : slide, new Rect(0, 0, area.Width, area.Height), scale,
            returning ? motion.OutgoingOpacity : null, returning ? motion.OutgoingTransforms : null, returning ? motion.OutgoingParts : null);
        context.Pop();
        context.Pop();
        context.Pop();
        context.Pop();
    }

    private void DrawSlide(DrawingContext context, Slide slide, Rect area, double scale, ImmutableDictionary<Guid, double>? opacities = null,
        ImmutableDictionary<Guid, SlideAnimationTransform>? transforms = null,
        ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? parts = null)
    {
        if (opacities is null && _objects is { } frame && frame.SlideId == slide.Id)
        {
            opacities = frame.Opacities;
            transforms = frame.Transforms;
            parts = frame.Parts;
        }
        context.DrawRectangle(ColorOf(slide.Background, DefaultPaper), null, area);
        context.PushClip(new RectangleGeometry(area));
        foreach (var item in slide.InheritedArtwork) DrawObject(context, item, area, scale, 1, false, null);
        if (EditingView?.ShowGrid == true) DrawGrid(context, area, scale);
        foreach (var item in slide.Objects)
        {
            double opacity = opacities?.GetValueOrDefault(item.Id, 1) ?? 1;
            if (CropDraft is { } cropped && CropSource is { } source && item.Id == cropped.Id)
            {
                if (cropped.Crop is not null || cropped.HasPictureOutline)
                {
                    var sourceGeometry = PictureGeometry(source, area, scale);
                    var cropGeometry = PictureGeometry(cropped, area, scale);
                    context.PushClip(new CombinedGeometry(GeometryCombineMode.Exclude, sourceGeometry, cropGeometry));
                    DrawObject(context, source with { PictureOpacity = null }, area, scale, opacity * .32, false, null);
                    context.Pop();
                }
                DrawObject(context, cropped with { PictureOpacity = null }, area, scale, opacity, false, null);
                continue;
            }
            bool selected = SelectedObjects.Contains(item.Id);
            var drawing = PictureOpacityPreview is { } preview && preview.Picture == item.Id
                ? item with { PictureOpacity = preview.Opacity } : item;
            DrawObject(context, drawing, area, scale, opacity, selected, null, opacities, transforms, parts);
        }
        if (EditingView is { } view) DrawGuides(context, area, scale, view, PreviewTransform);
        context.Pop();
    }

    private static Geometry PictureGeometry(SlideObject item, Rect area, double scale)
    {
        var bounds = item.Bounds;
        var rect = new Rect(area.X + bounds.X * scale, area.Y + bounds.Y * scale, bounds.Width * scale, bounds.Height * scale);
        var outline = SlidePictureVisuals.Outline(item, rect);
        var geometry = item.PictureOutline is null ? outline
            : new CombinedGeometry(GeometryCombineMode.Intersect, new RectangleGeometry(rect), outline);
        var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        if (ArtworkTransform(item, center) is { } transform) geometry.Transform = transform;
        return geometry;
    }

    private static Transform? ArtworkTransform(SlideObject item, Point center)
    {
        var rotation = item.Rotation == 0 ? null : new RotateTransform(item.Rotation, center.X, center.Y);
        if (!SlideObjectTree.ReflectArtwork(item)) return rotation;

        var reflection = new ScaleTransform(item.FlipHorizontal ? -1 : 1, item.FlipVertical ? -1 : 1, center.X, center.Y);
        // Compose local reflection before rotation so the draw backend receives the same matrix as the crop geometry.
        return rotation is null ? reflection : new MatrixTransform(reflection.Value * rotation.Value);
    }

    private void DrawMorph(DrawingContext context, Rect area, double scale, SlideMorphFrame morph,
        ImmutableArray<SlideObject> outgoing, ImmutableArray<SlideObject> incoming)
    {
        if (morph.BackgroundProgress < 1)
        {
            context.DrawRectangle(ColorOf(morph.PreviousBackground, DefaultPaper), null, area);
            context.PushOpacity(morph.BackgroundProgress);
        }
        context.DrawRectangle(ColorOf(morph.Background, DefaultPaper), null, area);
        if (morph.BackgroundProgress < 1) context.Pop();
        if (!outgoing.SequenceEqual(incoming))
        {
            foreach (var item in outgoing) DrawObject(context, item, area, scale, 1 - morph.BackgroundProgress, false, null);
            foreach (var item in incoming) DrawObject(context, item, area, scale, morph.BackgroundProgress, false, null);
        }
        else
            foreach (var item in incoming) DrawObject(context, item, area, scale, 1, false, null);
        foreach (var layer in morph.Layers)
            DrawObject(context, layer.Object, area, scale, layer.Opacity, false, layer.CornerFraction,
                transforms: layer.AnimationTransforms, parts: layer.AnimationParts);
    }

    private void DrawObject(DrawingContext context, SlideObject item, Rect area, double scale, double opacity,
        bool selected, double? corner, ImmutableDictionary<Guid, double>? opacities = null,
        ImmutableDictionary<Guid, SlideAnimationTransform>? transforms = null,
        ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? parts = null)
    {
        if (item.Hidden || opacity <= 0) return;
        selected |= EditingView is not null && FocusedLayer == item.Id;
        item = DocumentOutput.FitSlideTextFrame(item);
        var pose = transforms?.GetValueOrDefault(item.Id, SlideAnimationTransform.Identity) ?? SlideAnimationTransform.Identity;
        bool animated = pose != SlideAnimationTransform.Identity;
        if (animated)
        {
            var matrix = SlideAnimationGeometry.Matrix(item, pose);
            context.PushTransform(new MatrixTransform(new Matrix(matrix.M11, matrix.M12, matrix.M21, matrix.M22,
                area.X + scale * matrix.M31 - area.X * matrix.M11 - area.Y * matrix.M21,
                area.Y + scale * matrix.M32 - area.X * matrix.M12 - area.Y * matrix.M22)));
        }
        if (item.Group is { } group)
        {
            foreach (var child in group.Children)
                DrawObject(context, SlideObjectTree.Place(item, child), area, scale,
                    opacity * (opacities?.GetValueOrDefault(child.Id, 1) ?? 1), false, null, opacities, transforms, parts);
            if (selected)
            {
                var frame = ScreenBounds();
                bool rotated = item.Rotation != 0;
                if (rotated) context.PushTransform(new RotateTransform(item.Rotation, frame.Left + frame.Width / 2, frame.Top + frame.Height / 2));
                var pen = new Pen(SelectionBrush, 1.5) { DashStyle = new DashStyle([5d, 3d], 0) };
                DocumentDrawing.DrawRectangle(context, null, pen, frame);
                if (rotated) context.Pop();
            }
            if (animated) context.Pop();
            return;
        }
        bool fade = opacity < 1 && item.Kind != SlideObjectKind.Image;
        if (fade) context.PushOpacity(opacity);
        var bounds = ScreenBounds();
        var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        var transform = ArtworkTransform(item, center);
        if (transform is not null) context.PushTransform(transform);
        var brush = ColorOf(item.Fill, null);
        var outline = item.Stroke is { } stroke ? new Pen(ColorOf(stroke, DefaultInk)!, Math.Max(.65, scale)) : null;
        var partAppearances = parts?.GetValueOrDefault(item.Id);
        var background = PartAppearance(partAppearances, SlideAnimationPartKind.ShapeBackground);
        using (BeginPart(context, background, bounds, scale, scale))
        {
            if (item.Effects?.Display is { } effects && SlideShapeEffects.SupportsSilhouette(item))
            {
                foreach (var layer in effects.Layers(item))
                {
                    if (layer.Clip is { } clip) context.PushClip(new RectangleGeometry(EffectBounds(clip)));
                    var fill = new SolidColorBrush(Color.FromArgb((byte)(layer.Color >> 24), (byte)(layer.Color >> 16),
                        (byte)(layer.Color >> 8), (byte)layer.Color));
                    var frame = EffectBounds(layer.Bounds);
                    if (item.Kind == SlideObjectKind.Ellipse)
                        DocumentDrawing.DrawEllipse(context, fill, null, new Point(frame.X + frame.Width / 2,
                            frame.Y + frame.Height / 2), frame.Width / 2, frame.Height / 2);
                    else DocumentDrawing.DrawRectangle(context, fill, null, frame);
                    if (layer.Clip is not null) context.Pop();
                }
                if (effects.SoftEdge is not null) brush = null;
            }
            if (corner is { } radius)
            {
                if (brush is not null || outline is not null)
                    context.DrawRoundedRectangle(brush, outline, bounds, bounds.Width * radius / 2, bounds.Height * radius / 2);
            }
            else switch (item.Kind)
            {
                case SlideObjectKind.Table:
                    DrawTable(context, item.Table!, bounds, scale, selected && item.Id == SelectedObject ? SelectedCells : null);
                    break;
                case SlideObjectKind.Chart:
                    DrawChart(context, item, bounds, scale, partAppearances);
                    break;
                case SlideObjectKind.Image:
                    if (item.HasPictureOutline)
                        context.PushClip(SlidePictureVisuals.Outline(item, bounds));
                    DrawImage(context, item, bounds, opacity * (item.PictureOpacity ?? 1));
                    if (item.HasPictureOutline) context.Pop();
                    break;
                case SlideObjectKind.Media:
                    DrawMedia(context, item, bounds, scale);
                    break;
                case SlideObjectKind.Line:
                    var pen = outline ?? new Pen(ColorOf(item.Color, DefaultInk)!, Math.Max(.65, scale));
                    if (item.Connector is null)
                        context.DrawLine(pen, new Point(bounds.Left, bounds.Top), new Point(bounds.Right, bounds.Bottom));
                    else
                    {
                        if (selected) pen = new Pen(SelectionBrush, Math.Max(1.65, scale));
                        var path = SlideConnectorGeometry.GetPath(item);
                        for (int segment = 1; segment < path.Length; segment++)
                            context.DrawLine(pen, Screen(path[segment - 1]), Screen(path[segment]));
                    }
                    break;
                case SlideObjectKind.Ellipse:
                    DocumentDrawing.DrawEllipse(context, brush, outline, center, bounds.Width / 2, bounds.Height / 2);
                    break;
                default:
                    DocumentDrawing.DrawRectangle(context, brush, outline, bounds);
                    break;
            }
        }
        if (item.Kind is not (SlideObjectKind.Image or SlideObjectKind.Table or SlideObjectKind.Chart or SlideObjectKind.Media) &&
            (item.Text.Length > 0 || item.RichText is not null) && bounds.Width > 1 && bounds.Height > 1)
            Text(context, item, bounds, scale, partAppearances);
        else if (EditingView is not null && item.Design is { PlaceholderType: "title" or "ctrTitle" or "body" or "obj" or "subTitle" } placeholder &&
            bounds.Width >= 36 && bounds.Height >= 18)
        {
            var border = new Pen(SelectionBrush, .85) { DashStyle = new DashStyle([4d, 3d], 0) };
            DocumentDrawing.DrawRectangle(context, null, border, bounds);
            string prompt = SlideDesignProjection.IsTitle(placeholder.PlaceholderType) ? "添加标题" :
                placeholder.PlaceholderType == "subTitle" ? "添加副标题" : "添加正文";
            Text(context, item with { Text = prompt, Color = "#5C6E64",
                Bold = false, PointSize = Math.Min(16, item.PointSize) }, bounds, scale);
        }
        if (selected && item.Connector is null) DocumentDrawing.DrawRectangle(context, null, new Pen(SelectionBrush, 1.5), bounds);
        if (transform is not null) context.Pop();
        if (fade) context.Pop();
        if (animated) context.Pop();

        Point Screen(SlideConnectorPoint point) => new(bounds.Left + point.X * scale, bounds.Top + point.Y * scale);

        Rect ScreenBounds() => EffectBounds(item.Bounds);
        Rect EffectBounds(LogicalBounds frame) => new(area.X + frame.X * scale, area.Y + frame.Y * scale,
            frame.Width * scale, frame.Height * scale);
    }

    private void DrawChart(DrawingContext context, SlideObject item, Rect bounds, double scale,
        ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>? parts)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        double width = Math.Max(180, item.Bounds.Width), height = Math.Max(180, item.Bounds.Height);
        var frame = new Rect(0, 0, width, height);
        using (BeginPart(context, PartAppearance(parts, SlideAnimationPartKind.ChartBackground), bounds, scale, scale))
            context.DrawRectangle(DefaultPaper, null, bounds);
        double xScale = bounds.Width / width, yScale = bounds.Height / height;
        context.PushTransform(new TranslateTransform(bounds.X, bounds.Y));
        context.PushTransform(new ScaleTransform(xScale, yScale));
        item.Chart!.DrawBuild(new JaliumChartDrawing(context, ChartPaint), width, height,
            parts is null ? null : part => BeginPart(context, parts.GetValueOrDefault(part, SlideAnimationPartFrame.Identity),
                frame, scale / xScale, scale / yScale));
        context.Pop();
        context.Pop();
    }

    private Brush ChartPaint(WorksheetChartPaint paint) => ColorOf(paint switch
    {
        WorksheetChartPaint.Ink => "#182B25", WorksheetChartPaint.Muted => "#586862", WorksheetChartPaint.Rule => "#DCE5DE",
        WorksheetChartPaint.SeriesOne => "#267C68", WorksheetChartPaint.SeriesTwo => "#5266B9",
        WorksheetChartPaint.SeriesThree => "#BA6A38", WorksheetChartPaint.SeriesFour => "#885B9E",
        WorksheetChartPaint.SeriesFive => "#328295", _ => "#916D36"
    }, DefaultInk)!;

    private void DrawTable(DrawingContext context, SlideTable table, Rect bounds, double scale, SlideTableRange? selection)
    {
        var cells = table.Layout(new(bounds.X / scale, bounds.Y / scale, bounds.Width / scale, bounds.Height / scale)).ToArray();
        foreach (var cell in cells)
            if (ColorOf(cell.Cell.Fill, null) is { } brush)
                context.DrawRectangle(brush, null, ToScreen(cell.Bounds));
        foreach (var cell in cells)
        {
            var rect = ToScreen(cell.Bounds);
            if (cell.Cell.Borders is { } borders)
            {
                Edge(borders.Left, rect.Left, rect.Top, rect.Left, rect.Bottom);
                Edge(borders.Right, rect.Right, rect.Top, rect.Right, rect.Bottom);
                Edge(borders.Top, rect.Left, rect.Top, rect.Right, rect.Top);
                Edge(borders.Bottom, rect.Left, rect.Bottom, rect.Right, rect.Bottom);
            }
            if (selection is { } selected && cell.Range.Intersects(selected))
                DocumentDrawing.DrawRectangle(context, null, new Pen(SelectionBrush, 2), rect);
            if (cell.Cell.Text.Length == 0 || cell.Cell.RichText is null && cell.Cell.PointSize * scale < 2)
                continue;
            var textBounds = ToScreen(cell.TextBounds);
            if (textBounds.Width < 1 || textBounds.Height < 1)
                continue;
            context.PushClip(new RectangleGeometry(rect));
            if (cell.TextRotation != 0)
                context.PushTransform(new RotateTransform(cell.TextRotation, rect.Left + rect.Width / 2, rect.Top + rect.Height / 2));
            if (cell.Cell.RichText is { } rich)
            {
                var item = cell.RichTextObject();
                DrawRichText(context, item, item.TextBox!, rich, textBounds, scale, cell.Cell.Italic, showOverflow: false);
            }
            else
                DrawTextBlock(context, cell.Cell.Text, textBounds, Math.Max(1, cell.Cell.PointSize * scale),
                    ColorOf(cell.Cell.Color, DefaultInk)!, cell.Cell.Font ?? "Segoe UI", cell.Cell.Bold, cell.Cell.Italic,
                    cell.Cell.Alignment, cell.Cell.Anchor);
            if (cell.TextRotation != 0)
                context.Pop();
            context.Pop();
        }

        Rect ToScreen(LogicalBounds box) => new(box.X * scale, box.Y * scale, box.Width * scale, box.Height * scale);
        void Edge(SlideTableBorder? edge, double x1, double y1, double x2, double y2)
        {
            if (edge is not null)
                context.DrawLine(new Pen(ColorOf(edge.Color, DefaultInk)!, Math.Max(.35, edge.Width * scale)), new Point(x1, y1), new Point(x2, y2));
        }
    }

    private void DrawMedia(DrawingContext context, SlideObject item, Rect bounds, double scale)
    {
        if (item.AssetId is { } id && Images?.Get(id) is not null)
        {
            DrawImage(context, item, bounds);
            return;
        }
        var media = item.Media!;
        DocumentDrawing.DrawRectangle(context, ColorOf("#EDF4F0", DefaultPaper), new Pen(ColorOf("#C5DACF", DefaultInk)!, .8), bounds);
        if (bounds.Width < 30 || bounds.Height < 14) return;
        string label = media.Kind == SlideMediaKind.Audio ? "音频" : "视频";
        context.PushClip(new RectangleGeometry(bounds));
        Text(context, item with { Kind = SlideObjectKind.Text, Text = $"{label} · {media.Name}",
            PointSize = Math.Clamp(item.Bounds.Height * .2, 9, 21), Bold = true, Color = "#214738", TextBox = null }, bounds, scale);
        context.Pop();
    }

    private void DrawImage(DrawingContext context, SlideObject item, Rect bounds, double opacity = 1)
    {
        if (opacity <= 0 || DrawVector(context, item, bounds, opacity)) return;
        if (opacity < 1) context.PushOpacity(opacity);
        if (item.AssetId is not { } id || Images?.Get(id) is not { } image)
        {
            var outline = new Pen(DefaultInk, 0.7);
            DocumentDrawing.DrawRectangle(context, null, outline, bounds);
            context.DrawLine(outline, new Point(bounds.Left, bounds.Top), new Point(bounds.Right, bounds.Bottom));
        }
        else if (item.Crop is not { } crop)
            context.DrawImage(image, bounds);
        else
        {
            double width = bounds.Width / (1 - crop.Left - crop.Right);
            double height = bounds.Height / (1 - crop.Top - crop.Bottom);
            context.PushClip(new RectangleGeometry(bounds));
            context.DrawImage(image, new Rect(bounds.X - width * crop.Left, bounds.Y - height * crop.Top, width, height));
            context.Pop();
        }
        if (opacity < 1) context.Pop();
    }

    private void Text(DrawingContext context, SlideObject item, Rect bounds, double scale,
        ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>? parts = null)
    {
        var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
        if (item.RichText is { } rich)
        {
            DrawRichText(context, item, box, rich, bounds, scale, parts: parts);
            return;
        }
        if (box.Columns > 1 || box.Fit != SlideTextFit.Default || box.Direction != SlideTextDirection.Horizontal)
        {
            DrawRichText(context, item, box, SlideRichText.FromPlainText(item.Text), bounds, scale, parts: parts);
            return;
        }
        var content = box.ContentBounds(item.Bounds);
        DrawTextBlock(context, item.Text, new Rect(bounds.Left + box.LeftInset * scale, bounds.Top + box.TopInset * scale,
                content.Width * scale, content.Height * scale),
            Math.Max(.01, item.PointSize * box.FontScale * scale), ColorOf(item.Color, DefaultInk)!,
            box.LatinFont ?? SlideTextBox.DefaultLatinFont, item.Bold, false, item.Alignment, SlideCellAnchor.Top, box, scale, parts);
    }

    private static void DrawTextBlock(DrawingContext context, string value, Rect rect, double pointSize, Brush brush,
        string font, bool bold, bool italic, ParagraphAlignment alignment, SlideCellAnchor anchor,
        SlideTextBox? box = null, double scale = 1, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>? parts = null)
    {
        bool grows = box?.Fit == SlideTextFit.GrowShape, wrap = box?.Wrap ?? true;
        if ((!grows || wrap) && rect.Width <= 0 || !grows && rect.Height <= 0)
            return;
        var latin = Face(font);
        string eastAsianFamily = box?.EastAsianFont ?? SlideTextBox.DefaultEastAsianFont;
        bool separateFamilies = box is not null && !font.Equals(eastAsianFamily, StringComparison.OrdinalIgnoreCase);
        var eastAsian = separateFamilies ? Face(eastAsianFamily) : latin;
        var latinSample = FormatRun("Ag", latin);
        var boxMetrics = box?.LineMetrics(pointSize, latinSample.Baseline, latinSample.LineHeight);
        double advance = boxMetrics is { } lineMetrics ? box!.LineAdvance(lineMetrics.Height / scale) * scale : 0;
        var lines = new List<(StageTextLine Line, bool EndsParagraph, int Paragraph)>();
        double height = 0;
        string[] textParagraphs = value.ReplaceLineEndings("\n").Split('\n');
        for (int paragraphIndex = 0; paragraphIndex < textParagraphs.Length; paragraphIndex++)
        {
            if (!grows && height >= rect.Height)
                break;
            string paragraph = textParagraphs[paragraphIndex];
            if (!wrap)
            {
                lines.Add((Format(paragraph), true, paragraphIndex));
                height += advance;
                continue;
            }
            var graphemes = StringInfo.ParseCombiningCharacters(paragraph);
            int start = 0;
            do
            {
                int end = start;
                var line = Format("");
                if (start < graphemes.Length)
                {
                    // A bounded probe avoids measuring the rest of a long cell on each rendered line.
                    int maximum = Math.Min(graphemes.Length, start + Math.Max(16, (int)Math.Ceiling(rect.Width / pointSize) * 10));
                    int low = start + 1, high = maximum;
                    while (low <= high)
                    {
                        int middle = (low + high) / 2;
                        if (Format(paragraph[Offset(start)..Offset(middle)]).Width <= rect.Width)
                        {
                            end = middle;
                            low = middle + 1;
                        }
                        else high = middle - 1;
                    }
                    if (end == start)
                        end++;
                    int next = end;
                    if (end < graphemes.Length && !char.IsWhiteSpace(paragraph[Offset(end)]))
                    {
                        for (int gap = end - 1; gap > start; gap--)
                            if (char.IsWhiteSpace(paragraph[Offset(gap)]))
                            {
                                end = gap;
                                next = gap + 1;
                                break;
                            }
                    }
                    line = Format(paragraph[Offset(start)..Offset(end)].TrimEnd());
                    start = next;
                    while (start < graphemes.Length && char.IsWhiteSpace(paragraph[Offset(start)])) start++;
                }
                lines.Add((line, start == graphemes.Length, paragraphIndex));
                height += box is null ? Math.Max(pointSize * 1.2, line.Height) : advance;
            } while (start < graphemes.Length && (grows || height < rect.Height));

            int Offset(int index) => index == graphemes.Length ? paragraph.Length : graphemes[index];
        }
        if (lines.Count == 0)
            return;
        double textHeight = boxMetrics is { } metrics ? height - advance + metrics.Height : height;
        if (grows)
            rect = new Rect(rect.X, rect.Y, wrap ? rect.Width : Math.Max(rect.Width, lines.Max(item => item.Line.Width)),
                Math.Max(rect.Height, textHeight));
        double free = Math.Max(0, rect.Height - textHeight);
        double top = rect.Top + (box?.Offset(rect.Height, textHeight) ??
            (anchor == SlideCellAnchor.Center ? free / 2 : anchor == SlideCellAnchor.Bottom ? free : 0));
        bool movingParts = HasMotion(parts);
        var clip = new RectangleGeometry(rect);
        if (!movingParts) context.PushClip(clip);
        foreach (var (line, endsParagraph, paragraphIndex) in lines)
        {
            var appearance = PartAppearance(parts, SlideAnimationPartKind.Paragraph, paragraphIndex);
            double increment = box is null ? Math.Max(pointSize * 1.2, line.Height) : advance;
            if (appearance.Opacity <= 0)
            {
                top += increment;
                continue;
            }
            using var layer = BeginPart(context, appearance, rect, scale, scale);
            if (movingParts) context.PushClip(clip);
            double remaining = Math.Max(0, rect.Width - line.Width);
            double left = rect.Left + (alignment == ParagraphAlignment.Center ? remaining / 2 : alignment == ParagraphAlignment.Right ? remaining : 0);
            if (alignment == ParagraphAlignment.Justify && !endsParagraph && remaining > 0)
            {
                var words = Regex.Split(line.Text, @"\s+");
                if (words.Length > 1)
                {
                    var wordRuns = words.Select(Format).ToArray();
                    double gap = Math.Max(0, (rect.Width - wordRuns.Sum(word => word.Width)) / (wordRuns.Length - 1));
                    foreach (var word in wordRuns)
                    {
                        Draw(word, left);
                        left += word.Width + gap;
                    }
                }
                else Draw(line, left);
            }
            else Draw(line, left);
            top += increment;
            if (movingParts) context.Pop();
        }
        if (!movingParts) context.Pop();

        Typeface Face(string family) => new(new FontFamily(family), italic ? FontStyles.Italic : FontStyles.Normal,
            bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);

        FormattedText FormatRun(string text, Typeface family) => FormatTextRun(text, family, pointSize, brush);

        StageTextLine Format(string text)
        {
            if (!separateFamilies || text.Length == 0)
                return new StageTextLine(text, [FormatRun(text, latin)]);

            // Jalium measures a FormattedText item using its base font. Keep each font run
            // separate so wrapping and raster output measure the same face that they draw.
            List<FormattedText>? runs = null;
            bool usesEastAsian = Rune.TryGetRuneAt(text, 0, out var first) && SlideTextBox.UsesEastAsianFont(first.Value);
            int start = 0;
            var elements = StringInfo.GetTextElementEnumerator(text);
            while (elements.MoveNext())
            {
                int at = elements.ElementIndex;
                bool next = Rune.TryGetRuneAt(text, at, out var rune) && SlideTextBox.UsesEastAsianFont(rune.Value);
                if (next == usesEastAsian) continue;
                (runs ??= []).Add(FormatRun(text[start..at], usesEastAsian ? eastAsian : latin));
                start = at;
                usesEastAsian = next;
            }
            var last = FormatRun(text[start..], usesEastAsian ? eastAsian : latin);
            if (runs is null) return new StageTextLine(text, [last]);
            runs.Add(last);
            return new StageTextLine(text, runs);
        }

        void Draw(StageTextLine line, double left)
        {
            double baseline = top + (boxMetrics?.Ascent ?? line.Ascent);
            foreach (var run in line.Runs)
            {
                context.DrawText(run, new Point(left, baseline - run.Baseline));
                left += run.WidthIncludingTrailingWhitespace;
            }
        }
    }

    private readonly struct StageTextLine
    {
        internal StageTextLine(string text, IReadOnlyList<FormattedText> runs)
        {
            Text = text;
            Runs = runs;
            Width = 0;
            Ascent = 0;
            double descent = 0;
            for (int index = 0; index < runs.Count; index++)
            {
                var run = runs[index];
                Width += index == runs.Count - 1 ? run.Width : run.WidthIncludingTrailingWhitespace;
                Ascent = Math.Max(Ascent, run.Baseline);
                descent = Math.Max(descent, run.Height - run.Baseline);
            }
            Height = Ascent + descent;
        }

        internal string Text { get; }
        internal IReadOnlyList<FormattedText> Runs { get; }
        internal double Width { get; }
        internal double Ascent { get; }
        internal double Height { get; }
    }

    private Brush? ColorOf(string? value, Brush? fallback)
    {
        if (value is null)
            return fallback;
        if (_colors.TryGetValue(value, out var brush))
            return brush;
        brush = UiState.Brush(value);
        if (_colors.Count < 256) _colors[value] = brush;
        return brush;
    }
}

internal static class SlideFrameExtensions
{
    internal static Point DocumentPoint(this (Rect Bounds, double Scale) frame, Point point) =>
        new((point.X - frame.Bounds.X) / Math.Max(frame.Scale, .0001), (point.Y - frame.Bounds.Y) / Math.Max(frame.Scale, .0001));
}
