using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public enum SlideResizeHandle { TopLeft, Top, TopRight, Right, BottomRight, Bottom, BottomLeft, Left }

internal readonly record struct SlideTransformFrame(LogicalBounds Bounds, double Rotation)
{
    internal double CenterX => Bounds.X + Bounds.Width / 2;
    internal double CenterY => Bounds.Y + Bounds.Height / 2;

    internal (double X, double Y) Point(double x, double y)
    {
        var (dx, dy) = SlideObjectTree.Rotate(x, y, Rotation);
        return (CenterX + dx, CenterY + dy);
    }

    internal (double X, double Y) Handle(int x, int y) => Point(x * Bounds.Width / 2, y * Bounds.Height / 2);
}

internal readonly record struct SlideTransformPreview(Slide Slide, SlideTransformFrame Frame, SlideTranslation? Guides = null,
    bool Rejected = false);

/// <summary>Computes gesture previews from a single selection snapshot in slide coordinates.</summary>
internal sealed class SlideSelectionTransform
{
    private const double MaximumObjectSize = 14_400;
    private readonly SlideLayoutSelection _selection;
    private readonly (double Min, double Max) _scaleX, _scaleY;
    internal SlideTransformFrame Frame { get; }

    internal SlideSelectionTransform(Slide slide, IReadOnlySet<Guid> selection)
        : this(new SlideLayoutSelection(slide, selection)) { }

    internal SlideSelectionTransform(SlideLayoutSelection selection)
    {
        _selection = selection;
        Frame = Measure(selection);
        _scaleX = ScaleLimits(horizontal: true);
        _scaleY = ScaleLimits(horizontal: false);
    }

    internal static SlideTransformFrame Measure(SlideLayoutSelection selection) => selection.Items.Length == 1
        ? Measure(selection.Items[0].Projected)
        : new(SlideObjectLayout.Union(selection.Items.Select(item => SlideObjectLayout.Outline(item.Projected))), 0);

    private static SlideTransformFrame Measure(SlideObject item) => new(item.Bounds, item.Rotation);

    internal SlideTransformPreview Resize(SlideResizeHandle handle, double deltaX, double deltaY, bool preserveAspect, bool fromCenter,
        SlideSnapLayout? snap)
    {
        var (x, y) = Direction(handle);
        var start = Frame.Handle(x, y);
        var after = Size(deltaX, deltaY);
        if (after == Frame) return new(_selection.Slide, Frame);
        SlideTranslation? guides = null;
        if (snap is not null)
        {
            var at = after.Handle(x, y);
            var correction = snap.ResizeHandle(at.X, at.Y, (at.X - start.X, at.Y - start.Y), preserveAspect || x == 0 || y == 0);
            if (correction.X != 0 || correction.Y != 0)
                after = Size(at.X - start.X + correction.X, at.Y - start.Y + correction.Y);
            var final = after.Handle(x, y);
            guides = new(0, 0,
                correction.VerticalGuide is { } vertical && Math.Abs(final.X - vertical) < .001 ? vertical : null,
                correction.HorizontalGuide is { } horizontal && Math.Abs(final.Y - horizontal) < .001 ? horizontal : null);
        }
        return Apply(after, guides);

        SlideTransformFrame Size(double dx, double dy)
        {
            var bounds = Frame.Bounds;
            var (localX, localY) = SlideObjectTree.Rotate(dx, dy, -Frame.Rotation);
            double width = bounds.Width, height = bounds.Height, factor = fromCenter ? 2 : 1;
            double scaleX = x == 0 || width == 0 ? 1 : 1 + factor * x * localX / width;
            double scaleY = y == 0 || height == 0 ? 1 : 1 + factor * y * localY / height;
            if (preserveAspect && width > 0 && height > 0)
            {
                double horizontal = x * width, vertical = y * height;
                double scale = 1 + factor * (horizontal * localX + vertical * localY) /
                    (horizontal * horizontal + vertical * vertical);
                scaleX = scaleY = Math.Clamp(scale, Math.Max(_scaleX.Min, _scaleY.Min), Math.Min(_scaleX.Max, _scaleY.Max));
            }
            else
            {
                scaleX = Math.Clamp(scaleX, _scaleX.Min, _scaleX.Max);
                scaleY = Math.Clamp(scaleY, _scaleY.Min, _scaleY.Max);
            }
            double newWidth = width * scaleX, newHeight = height * scaleY;
            if (Math.Abs(newWidth - width) < 1e-8 && Math.Abs(newHeight - height) < 1e-8) return Frame;
            var center = fromCenter ? (Frame.CenterX, Frame.CenterY) : Frame.Point(x * (newWidth - width) / 2, y * (newHeight - height) / 2);
            return new(new(center.Item1 - newWidth / 2, center.Item2 - newHeight / 2, newWidth, newHeight), Frame.Rotation);
        }
    }

    internal SlideTransformPreview Rotate(double delta, bool step)
    {
        if (Math.Abs(delta % 360) < 1e-8) return new(_selection.Slide, Frame);
        double angle = SlideObjectTree.NormalizeAngle(Frame.Rotation % 360 + delta % 360);
        if (step) angle = SlideObjectTree.NormalizeAngle(Math.Round(angle / 15, MidpointRounding.AwayFromZero) * 15);
        return Math.Abs(angle - SlideObjectTree.NormalizeAngle(Frame.Rotation)) < 1e-8 ? new(_selection.Slide, Frame) : Apply(Frame with { Rotation = angle });
    }

    private SlideTransformPreview Apply(SlideTransformFrame frame, SlideTranslation? guides = null)
    {
        if (frame == Frame) return new(_selection.Slide, Frame, guides);
        bool single = _selection.Items.Length == 1;
        var updated = _selection.TryApply(item => single ? item with { Bounds = frame.Bounds, Rotation = frame.Rotation }
            : SlideObjectTree.Place(item, Frame.Bounds, frame.Bounds, frame.Rotation));
        if (updated is null) return new(_selection.Slide, Frame, Rejected: true);
        if (single && SlideObjectTree.Find(updated.Objects, _selection.Items[0].Projected.Id) is { } location)
            frame = Measure(Jalium.Works.Output.DocumentOutput.FitSlideTextFrame(location.Projected));
        return new(updated, frame, guides);
    }

    private (double Min, double Max) ScaleLimits(bool horizontal)
    {
        double minimum = 0, maximum = double.PositiveInfinity;
        foreach (var item in _selection.Items)
        {
            bool swapped = _selection.Items.Length > 1 && SlideObjectTree.SwapsScaleAxes(item.Projected.Rotation);
            var local = item.Location.Source.Bounds;
            double size = horizontal != swapped ? local.Width : local.Height;
            if (size == 0) continue;
            minimum = Math.Max(minimum, Math.Min(1, size) / size);
            maximum = Math.Min(maximum, size == MaximumObjectSize ? 1 : (MaximumObjectSize - 1e-8) / size);
        }
        return (minimum, maximum);
    }

    internal static (int X, int Y) Direction(SlideResizeHandle handle) => handle switch
    {
        SlideResizeHandle.TopLeft => (-1, -1),
        SlideResizeHandle.Top => (0, -1),
        SlideResizeHandle.TopRight => (1, -1),
        SlideResizeHandle.Right => (1, 0),
        SlideResizeHandle.BottomRight => (1, 1),
        SlideResizeHandle.Bottom => (0, 1),
        SlideResizeHandle.BottomLeft => (-1, 1),
        SlideResizeHandle.Left => (-1, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(handle))
    };
}
