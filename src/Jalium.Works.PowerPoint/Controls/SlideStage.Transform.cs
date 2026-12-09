using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Shapes;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

[TemplatePart(Name = "PART_TransformHandles", Type = typeof(Canvas))]
[TemplatePart(Name = "PART_RotationHandle", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_RotationStem", Type = typeof(Line))]
[TemplatePart(Name = "PART_TransformBounds", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TransformReadout", Type = typeof(ContentControl))]
public partial class SlideStage
{
    private const double RotationStemLength = 26;
    private static readonly SlideResizeHandle[] ResizeHandles = Enum.GetValues<SlideResizeHandle>();
    private readonly FrameworkElement?[] _resizeParts = new FrameworkElement?[ResizeHandles.Length];
    private readonly Rect[] _resizeAreas = new Rect[ResizeHandles.Length];
    private Canvas? _transformLayer;
    private FrameworkElement? _rotationPart, _transformBounds;
    private Line? _rotationStem;
    private ContentControl? _transformReadout;
    private Rect _rotationArea = Rect.Empty;
    private SlideTransformFrame? _handleFrame;
    private ObjectTransformDrag? _transformDrag;
    private SlideTransformPreview? _objectPreview;

    internal event Action<Slide, Slide>? TransformCompleted;
    internal Func<bool>? CommitCanvasInput { get; set; }

    private void BindTransformParts()
    {
        _transformLayer = GetTemplateChild("PART_TransformHandles") as Canvas;
        _rotationPart = GetTemplateChild("PART_RotationHandle") as FrameworkElement;
        _rotationStem = GetTemplateChild("PART_RotationStem") as Line;
        _transformBounds = GetTemplateChild("PART_TransformBounds") as FrameworkElement;
        _transformReadout = GetTemplateChild("PART_TransformReadout") as ContentControl;
        for (int i = 0; i < ResizeHandles.Length; i++)
        {
            _resizeParts[i] = GetTemplateChild($"PART_Resize{ResizeHandles[i]}") as FrameworkElement;
            _cropParts[i] = GetTemplateChild($"PART_Crop{ResizeHandles[i]}") as FrameworkElement;
        }
    }

    private void ViewportChanged(object? sender, SizeChangedEventArgs e)
    {
        if (IsDragging) CancelDrag();
        else DrawScene();
    }

    private bool StartTransform(Point pointer, int clickCount)
    {
        if (HandleAt(pointer) is null) return false;
        if (clickCount != 1 || CommitCanvasInput?.Invoke() == false ||
            _slide is not { } slide || _artwork is not { } artwork || HandleAt(pointer) is not { } handle) return true;
        Focus();
        if (CaptureMouse())
        {
            var transform = new SlideSelectionTransform(PowerPointSdk.FitTextFrames(slide, _selection), _selection);
            _transformDrag = new(slide, transform, handle, pointer, Snap(artwork.Frame().Scale));
        }
        return true;
    }

    private void UpdateTransform(Point pointer, ModifierKeys modifiers)
    {
        if (_transformDrag is not { } drag || _artwork?.Frame() is not { Scale: > 0 } view) return;
        drag.Pointer = pointer;
        var displacement = pointer - drag.Start;
        if (displacement.X * displacement.X + displacement.Y * displacement.Y < 9)
            _objectPreview = null;
        else if (drag.Handle.Resize is { } handle)
        {
            _objectPreview = drag.Transform.Resize(handle, displacement.X / view.Scale, displacement.Y / view.Scale,
                (modifiers & ModifierKeys.Shift) != 0, (modifiers & ModifierKeys.Control) != 0,
                (modifiers & ModifierKeys.Alt) == 0 ? drag.Snap : null);
        }
        else
        {
            var local = view.DocumentPoint(pointer);
            var start = view.DocumentPoint(drag.Start);
            var frame = drag.Transform.Frame;
            double x = local.X - frame.CenterX, y = local.Y - frame.CenterY;
            if ((x * x + y * y) * view.Scale * view.Scale < 16) return;
            double angle = (Math.Atan2(y, x) - Math.Atan2(start.Y - frame.CenterY, start.X - frame.CenterX)) * 180 / Math.PI;
            _objectPreview = drag.Transform.Rotate(angle, (modifiers & ModifierKeys.Shift) != 0);
        }
        if (_objectPreview is { } preview)
        {
            var fitted = PowerPointSdk.FitTextFrames(preview.Slide, _selection);
            if (!ReferenceEquals(fitted, preview.Slide))
                _objectPreview = preview with
                {
                    Slide = fitted,
                    Frame = SlideSelectionTransform.Measure(fitted.Objects.Where(item => _selection.Contains(item.Id)).ToArray())
                };
        }
        DrawScene();
    }

    protected override void OnQueryCursor(QueryCursorEventArgs e)
    {
        base.OnQueryCursor(e);
        if (e.Handled || _artwork is not { } artwork) return;
        if (_pictureOutline is { } outline)
        {
            e.Cursor = outline.Drag is null ? Cursors.Cross : Cursors.SizeAll;
            e.Handled = true;
            return;
        }
        var pointer = e.GetPosition(artwork);
        var hit = _pictureCropDrag is { } crop ? new TransformHandle(crop.Handle) : _transformDrag?.Handle ?? HandleAt(pointer);
        if (_handleFrame is { } frame && hit is { } handle)
        {
            if (handle.Resize is not { } resize) e.Cursor = Cursors.Hand;
            else
            {
                var (x, y) = SlideSelectionTransform.Direction(resize);
                double angle = SlideObjectTree.NormalizeAngle(Math.Atan2(y, x) * 180 / Math.PI + frame.Rotation);
                e.Cursor = ((int)Math.Floor((angle + 22.5) / 45) % 4) switch
                {
                    0 => Cursors.SizeWE, 1 => Cursors.SizeNWSE, 2 => Cursors.SizeNS, _ => Cursors.SizeNESW
                };
            }
            e.Handled = true;
        }
        else if (!IsCroppingPicture && (_guideDrag?.Candidate.Orientation ??
            (!IsDragging ? GuideTargetAt(pointer, e.KeyboardModifiers)?.Orientation : null)) is { } axis)
        {
            e.Cursor = axis == SlideGuideOrientation.Vertical ? Cursors.SizeWE : Cursors.SizeNS;
            e.Handled = true;
        }
    }

    private TransformHandle? HandleAt(Point artworkPoint)
    {
        if (_readOnly || _handleFrame is null || _artwork is not { } artwork || _transformLayer is not { } layer)
            return null;
        var point = artwork.TranslatePoint(artworkPoint, layer);
        if (_rotationArea.Contains(point)) return new TransformHandle(null);
        for (int i = 0; i < ResizeHandles.Length; i++)
            if (_resizeAreas[i].Contains(point)) return new TransformHandle(ResizeHandles[i]);
        return null;
    }

    private void RefreshTransformHandles()
    {
        _handleFrame = null;
        _rotationArea = Rect.Empty;
        Array.Fill(_resizeAreas, Rect.Empty);
        if (_transformLayer is not { } layer) return;
        if (_readOnly || TransformCompleted is null || IsMorphPreviewRunning || _stopAnimationPreview is not null ||
            _selection.IsEmpty || _guideDrag is not null || ActiveGuide() is not null ||
            _slide is not { } slide || _artwork is not { } artwork || artwork.Frame() is not { Scale: > 0 } view)
        {
            foreach (var part in _resizeParts) SetVisible(part, false);
            foreach (var part in _cropParts) SetVisible(part, false);
            SetVisible(_rotationPart, false);
            SetVisible(_rotationStem, false);
            SetVisible(_transformBounds, false);
            SetVisible(_transformReadout, false);
            return;
        }

        var crop = PictureCropDraft;
        var frame = crop is not null ? new SlideTransformFrame(crop.Bounds, crop.Rotation)
            : _objectPreview?.Frame ?? SlideSelectionTransform.Measure(PowerPointSdk.FitTextFrames(slide, _selection)
                .Objects.Where(item => _selection.Contains(item.Id)).ToArray());
        if (_preview is { } move)
            frame = frame with { Bounds = frame.Bounds with { X = frame.Bounds.X + move.X, Y = frame.Bounds.Y + move.Y } };
        _handleFrame = frame;
        var origin = artwork.TranslatePoint(new Point(view.Bounds.Left, view.Bounds.Top), layer);
        double scale = view.Scale;
        double width = frame.Bounds.Width * scale, height = frame.Bounds.Height * scale;
        double ruler = _view.ShowRulers ? SlideArtwork.RulerDepth : 0;
        var limit = artwork.TranslatePoint(new Point(ruler, ruler), layer);
        var visible = new Rect(Math.Max(0, limit.X), Math.Max(0, limit.Y), Math.Max(0, layer.ActualWidth - Math.Max(0, limit.X)),
            Math.Max(0, layer.ActualHeight - Math.Max(0, limit.Y)));

        for (int i = 0; i < ResizeHandles.Length; i++)
        {
            var handle = ResizeHandles[i];
            var (x, y) = SlideSelectionTransform.Direction(handle);
            bool spaced = width < 14 || height < 14 ? handle == SlideResizeHandle.BottomRight :
                (x != 0 || width >= 26) && (y != 0 || height >= 26);
            SetVisible(crop is null ? _cropParts[i] : _resizeParts[i], false);
            _resizeAreas[i] = PositionGrip(crop is null ? _resizeParts[i] : _cropParts[i], Screen(frame.Handle(x, y)),
                spaced && !IsDrawingPictureOutline);
        }
        var top = Screen(frame.Handle(0, -1));
        var rotation = Screen(frame.Point(0, -frame.Bounds.Height / 2 - RotationStemLength / scale));
        _rotationArea = PositionGrip(_rotationPart, rotation, crop is null);
        if (_rotationStem is { } stem)
        {
            stem.Visibility = UiState.Visible(!_rotationArea.IsEmpty && visible.Contains(top));
            stem.X1 = top.X; stem.Y1 = top.Y; stem.X2 = rotation.X; stem.Y2 = rotation.Y;
        }
        if (_transformBounds is { } outline)
        {
            outline.Visibility = UiState.Visible(crop is not null || _selection.Count > 1);
            outline.Width = width;
            outline.Height = height;
            var leftTop = Screen((frame.Bounds.X, frame.Bounds.Y));
            Canvas.SetLeft(outline, leftTop.X);
            Canvas.SetTop(outline, leftTop.Y);
            outline.RenderTransform = frame.Rotation == 0 ? null : new RotateTransform(frame.Rotation);
        }
        if (_transformReadout is { } readout)
        {
            bool show = _pictureCropDrag is not null ||
                _transformDrag is not null && _objectPreview is { } preview && !ReferenceEquals(preview.Slide, slide);
            readout.Visibility = UiState.Visible(show);
            if (show)
            {
                readout.Content = _transformDrag is { Handle.Resize: null }
                    ? frame.Rotation.ToString("0.#", CultureInfo.CurrentCulture) + "°"
                    : string.Create(CultureInfo.CurrentCulture, $"{frame.Bounds.Width:0.#} × {frame.Bounds.Height:0.#} pt");
                var pointer = artwork.TranslatePoint(_pictureCropDrag?.Pointer ?? _transformDrag!.Pointer, layer);
                Canvas.SetLeft(readout, Math.Clamp(pointer.X + 13, visible.Left + 4, Math.Max(visible.Left + 4, visible.Right - 124)));
                Canvas.SetTop(readout, Math.Clamp(pointer.Y + 14, visible.Top + 4, Math.Max(visible.Top + 4, visible.Bottom - 29)));
            }
        }

        Point Screen((double X, double Y) value) => new(origin.X + value.X * scale, origin.Y + value.Y * scale);

        Rect PositionGrip(FrameworkElement? part, Point center, bool enabled)
        {
            if (part is null) return Rect.Empty;
            bool show = enabled && visible.Contains(center);
            part.Visibility = UiState.Visible(show);
            if (!show) return Rect.Empty;
            double w = GripDimension(part.Width, part.ActualWidth), h = GripDimension(part.Height, part.ActualHeight);
            Canvas.SetLeft(part, center.X - w / 2);
            Canvas.SetTop(part, center.Y - h / 2);
            return new(center.X - w / 2 - 2, center.Y - h / 2 - 2, w + 4, h + 4);
        }

        static void SetVisible(FrameworkElement? part, bool show)
        { if (part is not null) part.Visibility = UiState.Visible(show); }

        static double GripDimension(double specified, double actual) => double.IsFinite(specified) && specified > 0
            ? specified : actual > 0 ? actual : 9;
    }

    private readonly record struct TransformHandle(SlideResizeHandle? Resize);

    private sealed class ObjectTransformDrag(Slide original, SlideSelectionTransform transform, TransformHandle handle, Point start, SlideSnapLayout snap)
    {
        internal Slide Original { get; } = original;
        internal SlideSelectionTransform Transform { get; } = transform;
        internal TransformHandle Handle { get; } = handle;
        internal Point Start { get; } = start;
        internal Point Pointer { get; set; } = start;
        internal SlideSnapLayout Snap { get; } = snap;
    }
}
