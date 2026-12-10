using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

internal readonly record struct SlidePathHandle(int Segment, int Control, SlideMotionPoint Point);
internal sealed record SlidePathGuide(SlideObject Target, SlideMotionPath Path)
{
    internal IEnumerable<SlidePathHandle> Handles()
    {
        yield return new(-1, 0, Path.Start);
        for (int i = 0; i < Path.Segments.Length; i++)
        {
            var segment = Path.Segments[i];
            yield return new(i, 0, segment.End);
            if (segment.Control1 is { } first && segment.Control2 is { } second)
            {
                yield return new(i, 1, first);
                yield return new(i, 2, second);
            }
        }
    }

    internal Point ScreenPoint(Rect area, double scale, double width, double height, SlideMotionPoint point)
    {
        var bounds = Target.Bounds;
        return new(area.X + (bounds.X + bounds.Width / 2 + point.X * width) * scale,
            area.Y + (bounds.Y + bounds.Height / 2 + point.Y * height) * scale);
    }
}

public partial class SlideStage
{
    private SlidePathGuide? _animationPath;
    private Action<SlideMotionPath>? _motionPathChanged;
    private AnimationPathDrag? _animationPathDrag;
    private bool _drawAnimationPath, _smoothAnimationPath;
    private Action? _animationPathInputChanged, _stopAnimationPreview;

    internal bool IsDrawingAnimationPath => _drawAnimationPath || _animationPathDrag?.Points is not null;

    internal void ShowAnimationPath(Guid? targetId, SlideMotionPath? path, Action<SlideMotionPath>? changed, Action? inputChanged)
    {
        if (path is null || targetId is null || _readOnly || _slide is null)
        {
            CancelAnimationPathInput();
            _animationPath = null;
            _motionPathChanged = null;
            _animationPathInputChanged = null;
        }
        else
        {
            var target = SlideObjectTree.Project(_slide.Objects, includeGroups: true).FirstOrDefault(item => item.Id == targetId);
            target = target is null ? null : DocumentOutput.FitSlideTextFrame(target);
            if (target is null)
            {
                ShowAnimationPath(null, null, null, null);
                return;
            }
            if (_animationPath?.Target.Id != targetId || _animationPath?.Path != path) CancelAnimationPathInput();
            _animationPath = new(target, path);
            _motionPathChanged = changed;
            _animationPathInputChanged = inputChanged;
        }
        DrawAnimationPathGuide();
    }

    internal bool ArmAnimationPath(bool smooth)
    {
        if (_animationPath is null || _artwork is null || _readOnly) return false;
        CancelConnectorInput();
        CancelAnimationPathInput();
        StopAnimationPreview();
        StopMorphPreview();
        Focus();
        _drawAnimationPath = true;
        _smoothAnimationPath = smooth;
        Cursor = Cursors.Cross;
        _animationPathInputChanged?.Invoke();
        return true;
    }

    internal void ShowAnimationPreview(SlideAnimationFrame? frame, Action? stop = null)
    {
        if (frame is not null) CancelConnectorInput();
        _stopAnimationPreview = frame is null ? null : stop;
        _artwork?.ShowObjects(frame is not null && _slide is { } slide ? new(slide.Id, frame.Opacities, frame.Transforms, frame.Parts) : null);
        if (_artwork is not null)
        {
            _artwork.SelectedObjects = frame is null ? _selection : ImmutableHashSet<Guid>.Empty;
            _artwork.InvalidateVisual();
        }
        RefreshTransformHandles();
        RefreshConnectorOverlay();
    }

    private void StopAnimationPreview() => _stopAnimationPreview?.Invoke();

    private bool BeginAnimationPathInput(Point point)
    {
        if (_artwork is null || _animationPath is not { } guide || _readOnly) return false;
        var frame = _artwork.Frame();
        if (frame.Scale <= 0) return false;
        var pointer = AnimationPathPoint(frame, guide, point);
        if (_drawAnimationPath)
        {
            if (!frame.Bounds.Contains(point)) return true;
            if (!pointer.IsValid || !CaptureMouse()) return true;
            _animationPathDrag = new(guide, default, default, [pointer]);
            _drawAnimationPath = false;
            return true;
        }

        SlidePathHandle? handle = null;
        double nearest = 64;
        foreach (var candidate in guide.Handles())
        {
            var location = guide.ScreenPoint(frame.Bounds, frame.Scale, _width, _height, candidate.Point);
            double dx = location.X - point.X, dy = location.Y - point.Y;
            double distance = dx * dx + dy * dy;
            if (distance >= nearest) continue;
            nearest = distance;
            handle = candidate;
        }
        if (handle is not { } hit || !CaptureMouse()) return false;
        Focus();
        _animationPathDrag = new(guide, hit, new(hit.Point.X - pointer.X, hit.Point.Y - pointer.Y), null);
        return true;
    }

    private void MoveAnimationPathInput(Point point, bool finish = false)
    {
        if (_artwork is null || _animationPathDrag is not { } drag) return;
        var frame = _artwork.Frame();
        if (frame.Scale <= 0) return;
        var pointer = AnimationPathPoint(frame, drag.Before, point);
        if (!pointer.IsValid) return;
        var path = drag.Before.Path;
        if (drag.Points is { } points)
        {
            var last = points[^1];
            double dx = (pointer.X - last.X) * _width * frame.Scale, dy = (pointer.Y - last.Y) * _height * frame.Scale;
            if (dx * dx + dy * dy < (finish ? .25 : 16)) return;
            if (points.Count == SlideMotionPath.MaximumSegments + 1) points[^1] = pointer;
            else points.Add(pointer);
            path = DrawnAnimationPath(points, _smoothAnimationPath);
        }
        else
        {
            var position = new SlideMotionPoint(pointer.X + drag.GrabOffset.X, pointer.Y + drag.GrabOffset.Y);
            if (!position.IsValid) return;
            var handle = drag.Handle;
            if (handle.Segment < 0) path = path with { Start = position };
            else
            {
                var segment = path.Segments[handle.Segment];
                var updated = handle.Control switch
                {
                    1 => segment with { Control1 = position }, 2 => segment with { Control2 = position },
                    _ => segment with { End = position }
                };
                path = path with { Segments = path.Segments.SetItem(handle.Segment, updated) };
            }
        }
        _animationPath = drag.Before with { Path = path };
        DrawAnimationPathGuide();
    }

    private void FinishAnimationPathInput(Point point)
    {
        if (_animationPathDrag is not { } drag) return;
        MoveAnimationPathInput(point, finish: true);
        var path = drag.Points is { Count: 1 } ? drag.Before.Path : _animationPath?.Path;
        _animationPathDrag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        Cursor = null;
        _animationPathInputChanged?.Invoke();
        if (path is { IsValid: true } && path != drag.Before.Path) _motionPathChanged?.Invoke(path);
    }

    private bool CancelAnimationPathInput()
    {
        if (!_drawAnimationPath && _animationPathDrag is null) return false;
        if (_animationPathDrag is { } drag) _animationPath = drag.Before;
        bool captured = _animationPathDrag is not null;
        _animationPathDrag = null;
        _drawAnimationPath = false;
        if (captured && IsMouseCaptured) ReleaseMouseCapture();
        Cursor = null;
        DrawAnimationPathGuide();
        _animationPathInputChanged?.Invoke();
        return true;
    }

    private void DrawAnimationPathGuide() => _artwork?.ShowPathGuide(_animationPath);

    private SlideMotionPoint AnimationPathPoint((Rect Bounds, double Scale) frame, SlidePathGuide guide, Point point)
    {
        var bounds = guide.Target.Bounds;
        var local = frame.DocumentPoint(point);
        return new((local.X - bounds.X - bounds.Width / 2) / _width, (local.Y - bounds.Y - bounds.Height / 2) / _height);
    }

    private static SlideMotionPath DrawnAnimationPath(List<SlideMotionPoint> points, bool smooth)
    {
        var segments = ImmutableArray.CreateBuilder<SlideMotionSegment>(points.Count - 1);
        for (int i = 1; i < points.Count; i++)
        {
            var from = points[i - 1];
            var to = points[i];
            if (smooth && points.Count > 2)
            {
                var previous = points[Math.Max(0, i - 2)];
                var next = points[Math.Min(points.Count - 1, i + 1)];
                var first = new SlideMotionPoint(from.X + (to.X - previous.X) / 6, from.Y + (to.Y - previous.Y) / 6);
                var second = new SlideMotionPoint(to.X - (next.X - from.X) / 6, to.Y - (next.Y - from.Y) / 6);
                segments.Add(first.IsValid && second.IsValid ? new(to, first, second) : new(to));
            }
            else segments.Add(new(to));
        }
        return new(points[0], segments.MoveToImmutable());
    }

    private sealed record AnimationPathDrag(SlidePathGuide Before, SlidePathHandle Handle, SlideMotionPoint GrabOffset,
        List<SlideMotionPoint>? Points);
}

public sealed partial class SlideArtwork
{
    private SlidePathGuide? _pathGuide;

    internal void ShowPathGuide(SlidePathGuide? guide)
    {
        if (_pathGuide == guide) return;
        _pathGuide = guide;
        InvalidateVisual();
    }

    private void DrawPathGuide(DrawingContext context, Rect area, double scale)
    {
        if (_pathGuide is not { } guide || _objects is not null) return;
        var path = new StreamGeometry();
        using (var draw = path.Open())
        {
            draw.BeginFigure(Screen(guide.Path.Start), false, guide.Path.Closed);
            foreach (var segment in guide.Path.Segments)
                if (segment.Control1 is { } first && segment.Control2 is { } second)
                    draw.BezierTo(Screen(first), Screen(second), Screen(segment.End), true, true);
                else draw.LineTo(Screen(segment.End), true, false);
        }
        var backdrop = new Pen(DefaultPaper, 4);
        var stroke = new Pen(SelectionBrush, 1.8) { DashStyle = new DashStyle([5d, 3d], 0) };
        context.DrawGeometry(null, backdrop, path);
        context.DrawGeometry(null, stroke, path);
        var previous = guide.Path.Start;
        foreach (var segment in guide.Path.Segments)
        {
            if (segment.Control1 is { } first && segment.Control2 is { } second)
            {
                context.DrawLine(stroke, Screen(previous), Screen(first));
                context.DrawLine(stroke, Screen(segment.End), Screen(second));
            }
            previous = segment.End;
        }
        foreach (var node in guide.Handles())
        {
            var point = Screen(node.Point);
            var fill = node.Segment == -1 ? SelectionBrush : DefaultPaper;
            double radius = node.Control != 0 ? 3 : 4.75;
            if (node.Control != 0)
                context.DrawRectangle(fill, new Pen(SelectionBrush, 1.3), new Rect(point.X - radius, point.Y - radius, radius * 2, radius * 2));
            else DocumentDrawing.DrawEllipse(context, fill, new Pen(SelectionBrush, 1.6), point, radius, radius);
        }

        Point Screen(SlideMotionPoint point) => guide.ScreenPoint(area, scale, SceneWidth, SceneHeight, point);
    }
}
