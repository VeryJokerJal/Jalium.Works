using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.UI.Media;

namespace Jalium.Works.PowerPoint;

/// <summary>The replaceable slide player templates use this layer to draw presentation marks.</summary>
public sealed class SlideShowMarkupLayer : FrameworkElement
{
    private static readonly Brush InkEdge = UiState.Brush("#FFFFFF");
    private static readonly Brush LaserHalo = new SolidColorBrush(Color.FromArgb(82, 255, 47, 68));
    private static readonly Brush LaserCore = UiState.Brush("#FFF5F5");

    public static readonly DependencyProperty InkBrushProperty = BrushProperty(nameof(InkBrush), "#D82842");
    public static readonly DependencyProperty LaserBrushProperty = BrushProperty(nameof(LaserBrush), "#FF2544");

    private static DependencyProperty BrushProperty(string name, string color) => DependencyProperty.Register(name,
        typeof(Brush), typeof(SlideShowMarkupLayer), new FrameworkPropertyMetadata(UiState.Brush(color), FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush InkBrush { get => (Brush)GetValue(InkBrushProperty)!; set => SetValue(InkBrushProperty, value); }
    public Brush LaserBrush { get => (Brush)GetValue(LaserBrushProperty)!; set => SetValue(LaserBrushProperty, value); }

    private readonly ConditionalWeakTable<SlideShowInkStroke, StreamGeometry> _paths = new();
    private SlideArtwork? _artwork;
    private SlideShowInteraction? _tools;
    private (Guid Slide, SlideShowPointer Mode, SlideShowInkPoint Last)? _gesture;
    private bool _pointing;

    public SlideShowMarkupLayer() => IsHitTestVisible = false;

    internal void Attach(SlideArtwork artwork, SlideShowInteraction tools)
    {
        _artwork = artwork;
        _tools = tools;
        artwork.SizeChanged += ArtworkResized;
        tools.MarksChanged += MarksChanged;
        MarksChanged(this, EventArgs.Empty);
    }

    internal void Detach()
    {
        if (_tools is not { } tools) return;
        tools.MarksChanged -= MarksChanged;
        if (_artwork is { } artwork) artwork.SizeChanged -= ArtworkResized;
        FinishGesture();
        StopPointing();
        _artwork = null;
        _tools = null;
        IsHitTestVisible = false;
        InvalidateVisual();
    }

    private void ArtworkResized(object? sender, SizeChangedEventArgs args) => InvalidateVisual();

    private void MarksChanged(object? sender, EventArgs args)
    {
        if (_tools is not { } tools) return;
        bool acceptsPointer = tools.Screen == SlideShowScreen.Slide && !tools.ArrowActive;
        if (_gesture is { } gesture && (!acceptsPointer || gesture.Mode != tools.Pointer ||
            gesture.Slide != tools.Ink.Slide || gesture.Mode == SlideShowPointer.Pen && tools.Ink.Draft.Count == 0))
            FinishGesture();
        if (!acceptsPointer || !tools.LaserActive) _pointing = false;
        IsHitTestVisible = acceptsPointer;
        Cursor = tools.Pointer switch
        {
            SlideShowPointer.Laser => Cursors.None,
            SlideShowPointer.Pen or SlideShowPointer.Eraser => Cursors.Cross,
            _ => null
        };
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonDown(args);
        if (args.Handled || _tools is not { } tools || _artwork is not { } artwork ||
            !TryPointer(args, artwork, out var point, out var scale, out bool inside) || !inside)
            return;

        args.Handled = true;
        if (tools.LaserActive)
        {
            _pointing = true;
            tools.MoveLaser(point);
        }
        else if (tools.Pointer is SlideShowPointer.Pen or SlideShowPointer.Eraser && CaptureMouse())
        {
            _gesture = (tools.Ink.Slide, tools.Pointer, point);
            if (tools.PenActive)
            {
                tools.Ink.Begin(point, Math.Min(artwork.SceneWidth, artwork.SceneHeight) * .0065);
                tools.RefreshInk();
            }
            else if (tools.Ink.Erase(point, point, 8 / scale))
                tools.RefreshInk();
        }
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        if (_tools is not { } tools || _artwork is not { } artwork ||
            !TryPointer(args, artwork, out var point, out double scale, out bool inside)) return;
        if (tools.LaserActive)
        {
            _pointing = inside;
            tools.MoveLaser(inside ? point : null);
        }
        else if (_gesture is not null)
        {
            if (args.LeftButton == MouseButtonState.Pressed) ExtendGesture(point, scale, finishing: false);
            else FinishGesture();
            args.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonUp(args);
        if (_gesture is null) return;
        if (_artwork is { } artwork && TryPointer(args, artwork, out var point, out double scale, out _))
            ExtendGesture(point, scale, finishing: true);
        FinishGesture();
        args.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs args)
    {
        base.OnMouseLeave(args);
        StopPointing();
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        FinishGesture();
    }

    private void ExtendGesture(SlideShowInkPoint point, double scale, bool finishing)
    {
        if (_gesture is not { } gesture || _tools is not { } tools) return;
        _gesture = (gesture.Slide, gesture.Mode, point);
        if (gesture.Mode == SlideShowPointer.Pen)
        {
            if (tools.Ink.Append(point, finishing ? 0 : .85 / scale)) tools.Redraw();
        }
        else if (tools.Ink.Erase(gesture.Last, point, 8 / scale))
            tools.RefreshInk();
    }

    private void FinishGesture()
    {
        if (_gesture is not { } gesture) return;
        _gesture = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (gesture.Mode == SlideShowPointer.Pen && _tools is { } tools && tools.Ink.Finish())
            tools.RefreshInk();
    }

    private void StopPointing()
    {
        if (!_pointing) return;
        _pointing = false;
        _tools?.MoveLaser(null);
    }

    private static bool TryPointer(MouseEventArgs args, SlideArtwork artwork, out SlideShowInkPoint point, out double scale, out bool inside)
    {
        var frame = artwork.Frame();
        var position = args.GetPosition(artwork);
        scale = frame.Scale;
        inside = frame.Bounds.Contains(position);
        var local = scale > 0 ? frame.DocumentPoint(position) : default;
        point = new(local.X, local.Y);
        return scale > 0 && double.IsFinite(local.X) && double.IsFinite(local.Y);
    }

    protected override void OnRender(DrawingContext context)
    {
        if (_tools is not { Screen: SlideShowScreen.Slide } tools || _artwork is not { } artwork ||
            artwork.Frame() is not { Scale: > 0 } frame)
            return;

        var origin = artwork.TranslatePoint(new(frame.Bounds.X, frame.Bounds.Y), this);
        var area = new Rect(origin.X, origin.Y, frame.Bounds.Width, frame.Bounds.Height);
        context.PushClip(new RectangleGeometry(area));
        context.PushTransform(new MatrixTransform(new Matrix(frame.Scale, 0, 0, frame.Scale, area.X, area.Y)));
        foreach (var stroke in tools.Ink.Strokes)
            DrawStroke(context, stroke.Points, stroke.Width, stroke.Points.Length > 1 ?
                _paths.GetValue(stroke, static item => CreatePath(item.Points)) : null);
        if (tools.Ink.Draft.Count != 0)
            DrawStroke(context, tools.Ink.Draft, tools.Ink.DraftWidth,
                tools.Ink.Draft.Count > 1 ? CreatePath(tools.Ink.Draft) : null);
        context.Pop();

        if (tools.LaserPoint is { } spot)
        {
            var point = new Point(area.X + spot.X * frame.Scale, area.Y + spot.Y * frame.Scale);
            context.DrawEllipse(LaserHalo, null, point, 11, 11);
            context.DrawEllipse(LaserBrush, null, point, 5.5, 5.5);
            context.DrawEllipse(LaserCore, null, point, 2.2, 2.2);
        }
        context.Pop();
    }

    private void DrawStroke(DrawingContext context, IReadOnlyList<SlideShowInkPoint> points, double width, Geometry? path)
    {
        if (path is not null)
        {
            context.DrawGeometry(null, InkPen(InkEdge, width * 1.55), path);
            context.DrawGeometry(null, InkPen(InkBrush, width), path);
        }
        else
        {
            var point = new Point(points[0].X, points[0].Y);
            context.DrawEllipse(InkEdge, null, point, width * .775, width * .775);
            context.DrawEllipse(InkBrush, null, point, width * .5, width * .5);
        }
    }

    private static Pen InkPen(Brush brush, double width) => new(brush, width)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round
    };

    private static StreamGeometry CreatePath(IReadOnlyList<SlideShowInkPoint> points)
    {
        var path = new StreamGeometry();
        using var drawing = path.Open();
        drawing.BeginFigure(new(points[0].X, points[0].Y), isFilled: false, isClosed: false);
        for (int index = 1; index < points.Count; index++)
            drawing.LineTo(new(points[index].X, points[index].Y), isStroked: true, isSmoothJoin: true);
        return path;
    }
}
