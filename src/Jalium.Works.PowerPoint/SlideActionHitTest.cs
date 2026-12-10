using System.Numerics;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

internal static class SlideActionHitTest
{
    internal readonly record struct Hit(SlideObject Root, SlideObject Object, SlideObject? Action, Guid? AnimationTrigger);

    internal static SlideObject? ObjectAt(Slide slide, double x, double y, double lineTolerance, Func<Guid, bool>? isVisible = null,
        IReadOnlyDictionary<Guid, SlideAnimationTransform>? transforms = null)
    {
        var hit = Find(slide, x, y, lineTolerance, isVisible, transforms: transforms);
        return hit?.Action ?? hit?.Object;
    }

    internal static Hit? Find(Slide slide, double x, double y, double lineTolerance, Func<Guid, bool>? isVisible = null,
        bool boundsForRoot = false, IReadOnlyDictionary<Guid, SlideAnimationTransform>? transforms = null, Func<Guid, bool>? isAnimationTrigger = null)
    {
        for (int index = slide.Objects.Length - 1; index >= 0; index--)
        {
            var root = slide.Objects[index];
            if (Visit(root, root, x, y, Matrix3x2.Identity) is { } hit) return hit;
        }
        return null;

        Hit? Visit(SlideObject root, SlideObject item, double localX, double localY, Matrix3x2 toSlide)
        {
            if (item.Hidden || isVisible?.Invoke(item.Id) == false) return null;
            var fitted = DocumentOutput.FitSlideTextFrame(item);
            if (transforms?.TryGetValue(item.Id, out var pose) == true && pose != SlideAnimationTransform.Identity)
            {
                var transform = SlideAnimationGeometry.Matrix(fitted, pose);
                if (!Matrix3x2.Invert(transform, out var inverse)) return null;
                var local = Vector2.Transform(new Vector2((float)localX, (float)localY), inverse);
                localX = local.X;
                localY = local.Y;
                toSlide = transform * toSlide;
            }

            if (item.Group is { } group)
            {
                for (int index = group.Children.Length - 1; index >= 0; index--)
                    if (Visit(root, SlideObjectTree.Place(item, group.Children[index]), localX, localY, toSlide) is { } hit)
                    {
                        if (hit.Action is null && item.ClickAction is not null)
                            hit = hit with { Action = SlideAnimationGeometry.Project(item, toSlide) };
                        if (hit.AnimationTrigger is null && isAnimationTrigger?.Invoke(item.Id) == true)
                            hit = hit with { AnimationTrigger = item.Id };
                        return hit;
                    }
                return null;
            }
            if (!Contains(fitted, localX, localY, lineTolerance, boundsForRoot && root.Id == item.Id)) return null;
            var displayed = SlideAnimationGeometry.Project(fitted, toSlide);
            return new(root.Id == item.Id ? displayed : root, displayed,
                displayed.ClickAction is not null || displayed.Media is not null ? displayed : null,
                isAnimationTrigger?.Invoke(item.Id) == true ? item.Id : null);
        }
    }

    private static bool Contains(SlideObject item, double x, double y, double lineTolerance, bool useBounds)
    {
        var bounds = item.Bounds;
        double halfWidth = bounds.Width / 2, halfHeight = bounds.Height / 2;
        var (dx, dy) = SlideObjectTree.Rotate(x - bounds.X - halfWidth, y - bounds.Y - halfHeight, -item.Rotation);
        if (useBounds && item.Connector is null) return Math.Abs(dx) <= halfWidth && Math.Abs(dy) <= halfHeight;
        if (item.Kind == SlideObjectKind.Line)
        {
            if (item.FlipHorizontal) dx = -dx;
            if (item.FlipVertical) dy = -dy;
            double localX = dx + halfWidth, localY = dy + halfHeight;
            if (item.Connector is null) return OnLine(localX, localY, bounds.Width, bounds.Height, lineTolerance);
            var vertices = SlideConnectorGeometry.GetPath(item);
            for (int index = 1; index < vertices.Length; index++)
            {
                var start = vertices[index - 1];
                var end = vertices[index];
                if (OnLine(localX - start.X, localY - start.Y, end.X - start.X, end.Y - start.Y, lineTolerance))
                    return true;
            }
            return false;
        }
        if (item.Kind == SlideObjectKind.Image)
        {
            if (item.FlipHorizontal) dx = -dx;
            if (item.FlipVertical) dy = -dy;
            return SlidePictureGeometry.Contains(item, dx + halfWidth, dy + halfHeight);
        }
        if (item.Kind != SlideObjectKind.Ellipse) return Math.Abs(dx) <= halfWidth && Math.Abs(dy) <= halfHeight;
        double nx = dx / halfWidth, ny = dy / halfHeight;
        return nx * nx + ny * ny <= 1;
    }

    private static bool OnLine(double x, double y, double width, double height, double tolerance)
    {
        double length = width * width + height * height;
        double along = length > 0 ? Math.Clamp((x * width + y * height) / length, 0, 1) : 0;
        double dx = x - along * width, dy = y - along * height;
        return dx * dx + dy * dy <= tolerance * tolerance;
    }
}
