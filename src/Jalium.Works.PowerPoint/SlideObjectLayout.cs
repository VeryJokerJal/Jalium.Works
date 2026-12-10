using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

public enum SlideArrangeKind { Left, HorizontalCenter, Right, Top, VerticalCenter, Bottom, DistributeHorizontally, DistributeVertically }
public enum SlideAlignmentTarget { Selection, Slide }

/// <summary>Document-coordinate movement and optional snapped lines, expressed in slide points.</summary>
public readonly record struct SlideTranslation(double X, double Y, double? VerticalGuide = null, double? HorizontalGuide = null);

internal sealed class SlideSnapLayout
{
    private readonly SlideViewSettings _view;
    private readonly LogicalBounds _area;
    private readonly double _width, _height, _tolerance;
    private readonly double[] _vertical, _horizontal;

    internal SlideSnapLayout(Slide slide, IReadOnlySet<Guid> selected, SlideViewSettings view, double width, double height, double tolerance)
        : this(new SlideLayoutSelection(slide, selected), view, width, height, tolerance) { }

    internal SlideSnapLayout(SlideLayoutSelection selection, SlideViewSettings view, double width, double height, double tolerance)
    {
        _view = view;
        _width = width;
        _height = height;
        _tolerance = tolerance;
        _area = SlideObjectLayout.Union(selection.Items.Select(item => SlideObjectLayout.Outline(item.Projected)));
        var vertical = new SortedSet<double>();
        var horizontal = new SortedSet<double>();
        if (view.SnapToGuides)
            foreach (var guide in view.Guides)
                (guide.Orientation == SlideGuideOrientation.Vertical ? vertical : horizontal).Add(guide.Position);
        if (view.SnapToObjects)
            foreach (var item in selection.SnapCandidates())
            {
                var outline = SlideObjectLayout.Outline(item);
                AddAnchors(vertical, outline.X, outline.Width);
                AddAnchors(horizontal, outline.Y, outline.Height);
            }
        _vertical = [.. vertical];
        _horizontal = [.. horizontal];

        static void AddAnchors(SortedSet<double> target, double start, double size)
        { target.Add(start); target.Add(start + size / 2); target.Add(start + size); }
    }

    internal SlideTranslation Resolve(double x, double y, bool bypass = false)
    {
        var left = ResolveAxis(_area.X, _area.Width, x, _width, _view.GridWidth, _vertical, bypass);
        var top = ResolveAxis(_area.Y, _area.Height, y, _height, _view.GridHeight, _horizontal, bypass);
        return new(left.Motion, top.Motion, left.Guide, top.Guide);
    }

    internal SlideTranslation Nudge(int horizontal, int vertical, bool large, bool bypass)
    {
        return Resolve(Propose(_area.X, horizontal, _view.GridWidth), Propose(_area.Y, vertical, _view.GridHeight), bypass);

        double Propose(double origin, int direction, double spacing)
        {
            if (direction == 0) return 0;
            int count = large ? 10 : 1;
            if (bypass || !_view.SnapToGrid) return direction * count;
            double current = origin / spacing;
            double line = direction > 0 ? Math.Floor(current + 1e-8) + count : Math.Ceiling(current - 1e-8) - count;
            return line * spacing - origin;
        }
    }

    internal SlideTranslation ResizeHandle(double x, double y, (double X, double Y) movement, bool constrained)
    {
        double? vertical = NearestCoordinate(_vertical, x, _tolerance), horizontal = NearestCoordinate(_horizontal, y, _tolerance);
        if (!constrained)
        {
            bool changesX = Math.Abs(movement.X) > 1e-8, changesY = Math.Abs(movement.Y) > 1e-8;
            return new(changesX ? (vertical ?? Grid(x, _view.GridWidth)) - x : 0,
                changesY ? (horizontal ?? Grid(y, _view.GridHeight)) - y : 0,
                changesX ? vertical : null, changesY ? horizontal : null);
        }

        double length = Math.Sqrt(movement.X * movement.X + movement.Y * movement.Y);
        if (length < 1e-8) return default;
        double axisX = movement.X / length, axisY = movement.Y / length;
        double offsetX = Along(vertical, x, axisX), offsetY = Along(horizontal, y, axisY);
        if (Math.Min(Math.Abs(offsetX), Math.Abs(offsetY)) <= _tolerance)
        {
            bool useX = Math.Abs(offsetX) <= Math.Abs(offsetY);
            double amount = useX ? offsetX : offsetY;
            return new(axisX * amount, axisY * amount, useX ? vertical : null, useX ? null : horizontal);
        }
        bool snapX = Math.Abs(axisX) >= Math.Abs(axisY);
        double distance = snapX ? (Grid(x, _view.GridWidth) - x) / axisX : (Grid(y, _view.GridHeight) - y) / axisY;
        return new(axisX * distance, axisY * distance);

        double Grid(double value, double spacing) => _view.SnapToGrid ? Math.Round(value / spacing, MidpointRounding.AwayFromZero) * spacing : value;

        static double Along(double? guide, double value, double component) => guide is { } line && Math.Abs(component) > 1e-8
            ? (line - value) / component : double.PositiveInfinity;
    }

    internal static double? NearestCoordinate(double[] coordinates, double value, double tolerance)
    {
        if (coordinates.Length == 0) return null;
        int index = Array.BinarySearch(coordinates, value);
        if (index >= 0) return coordinates[index];
        index = ~index;
        double above = index < coordinates.Length ? coordinates[index] : double.PositiveInfinity;
        double below = index > 0 ? coordinates[index - 1] : double.NegativeInfinity;
        double closest = value - below <= above - value ? below : above;
        return Math.Abs(closest - value) <= tolerance ? closest : null;
    }

    private (double Motion, double? Guide) ResolveAxis(double start, double size, double desired, double slideExtent,
        double grid, double[] guides, bool bypass)
    {
        if (desired == 0) return (0, null);
        double minimum = 1 - start - size, maximum = slideExtent - 1 - start;
        if (minimum > maximum || !double.IsFinite(size)) return (desired, null);
        if (bypass) return (Math.Clamp(desired, minimum, maximum), null);
        double? aligned = null, matched = null;
        double gap = _tolerance;
        Find(start); Find(start + size / 2); Find(start + size);
        if (aligned is { } exact) return (exact, matched);
        if (!_view.SnapToGrid) return (Math.Clamp(desired, minimum, maximum), null);
        double first = Math.Ceiling((start + minimum) / grid), last = Math.Floor((start + maximum) / grid);
        if (first > last) return (Math.Clamp(desired, minimum, maximum), null);
        double snapped = Math.Clamp(Math.Round((start + desired) / grid, MidpointRounding.AwayFromZero), first, last);
        return (snapped * grid - start, null);

        void Find(double anchor)
        {
            double proposed = anchor + desired;
            int index = Array.BinarySearch(guides, proposed);
            if (index < 0) index = ~index;
            for (int i = Math.Max(0, index - 2); i < Math.Min(guides.Length, index + 2); i++)
            {
                double guide = guides[i], movement = guide - anchor;
                double distance = Math.Abs(guide - proposed);
                if (distance > gap || aligned is not null && distance == gap || movement < minimum || movement > maximum ||
                    movement == 0 || Math.Sign(movement) != Math.Sign(desired)) continue;
                aligned = movement;
                matched = guide;
                gap = distance;
            }
        }
    }
}

internal static class SlideObjectLayout
{
    internal static LogicalBounds Outline(SlideObject item)
    {
        if (item.Group is not null)
        {
            var visible = SlideObjectTree.Project(item, includeHidden: false)
                .Select(DocumentOutput.FitSlideTextFrame).Select(Outline).ToArray();
            if (visible.Length > 0) return Union(visible);
        }
        if (item.Connector is not null)
        {
            var path = SlideConnectorGeometry.GetTransformedPath(item);
            double left = path.Min(point => point.X), top = path.Min(point => point.Y);
            return new(left, top, path.Max(point => point.X) - left, path.Max(point => point.Y) - top);
        }
        var bounds = item.Bounds;
        if (item.Rotation % 360 == 0) return bounds;
        double angle = item.Rotation % 360 * Math.PI / 180;
        double width = Math.Abs(bounds.Width * Math.Cos(angle)) + Math.Abs(bounds.Height * Math.Sin(angle));
        double height = Math.Abs(bounds.Width * Math.Sin(angle)) + Math.Abs(bounds.Height * Math.Cos(angle));
        return new(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height);
    }

    internal static LogicalBounds Union(IEnumerable<LogicalBounds> input)
    {
        using var bounds = input.GetEnumerator();
        if (!bounds.MoveNext()) throw new ArgumentException("请选择至少一个幻灯片对象。");
        double x = bounds.Current.X, y = bounds.Current.Y;
        double right = x + bounds.Current.Width, bottom = y + bounds.Current.Height;
        while (bounds.MoveNext())
        {
            var item = bounds.Current;
            x = Math.Min(x, item.X); y = Math.Min(y, item.Y);
            right = Math.Max(right, item.X + item.Width); bottom = Math.Max(bottom, item.Y + item.Height);
        }
        return new(x, y, right - x, bottom - y);
    }

    internal static Slide Translate(SlideLayoutSelection selection, SlideTranslation translation) =>
        selection.Apply(item => Shift(item, translation.X, translation.Y));

    internal static Slide? TryTranslate(SlideLayoutSelection selection, SlideTranslation translation) =>
        selection.TryApply(item => Shift(item, translation.X, translation.Y));

    internal static bool IsDistribution(SlideArrangeKind kind) => kind is SlideArrangeKind.DistributeHorizontally or SlideArrangeKind.DistributeVertically;

    internal static Slide Arrange(Slide slide, IReadOnlySet<Guid> selected, SlideArrangeKind kind, SlideAlignmentTarget target, double width, double height)
        => Arrange(new SlideLayoutSelection(slide, selected), kind, target, width, height);

    internal static Slide Arrange(SlideLayoutSelection selection, SlideArrangeKind kind, SlideAlignmentTarget target, double width, double height)
    {
        bool distribute = IsDistribution(kind);
        int minimum = distribute ? 3 : target == SlideAlignmentTarget.Selection ? 2 : 1;
        if (selection.Items.Length < minimum) throw new ArgumentException(distribute ? "等距分布至少需要三个对象。" : "对齐需要选择足够的对象。");
        var group = selection.Items.Select(entry => (Item: entry.Projected, Bounds: Outline(entry.Projected))).ToArray();
        bool horizontal = kind is SlideArrangeKind.Left or SlideArrangeKind.HorizontalCenter or SlideArrangeKind.Right or SlideArrangeKind.DistributeHorizontally;
        var range = target == SlideAlignmentTarget.Slide ? new(0, 0, width, height) : Union(group.Select(entry => entry.Bounds));
        var updates = new Dictionary<Guid, SlideObject>(group.Length);
        if (distribute)
        {
            // Stable order keeps the original layer order as the tie breaker for coincident objects.
            var ordered = group.OrderBy(entry => Start(entry.Bounds)).ToArray();
            double start = Start(range);
            double length = Extent(range);
            double spacing = (length - ordered.Sum(entry => Extent(entry.Bounds))) / (ordered.Length - 1);
            foreach (var entry in ordered)
            {
                Apply(entry.Item, start - Start(entry.Bounds));
                start += Extent(entry.Bounds) + spacing;
            }
        }
        else
        {
            double fraction = kind is SlideArrangeKind.HorizontalCenter or SlideArrangeKind.VerticalCenter ? .5 :
                kind is SlideArrangeKind.Right or SlideArrangeKind.Bottom ? 1 : 0;
            double reference = Start(range) + Extent(range) * fraction;
            foreach (var entry in group) Apply(entry.Item, reference - Start(entry.Bounds) - Extent(entry.Bounds) * fraction);
        }
        return selection.Apply(item => updates.GetValueOrDefault(item.Id, item));

        double Start(LogicalBounds bounds) => horizontal ? bounds.X : bounds.Y;
        double Extent(LogicalBounds bounds) => horizontal ? bounds.Width : bounds.Height;
        void Apply(SlideObject item, double delta)
        {
            if (!double.IsFinite(delta)) throw new InvalidDataException("对象坐标超出对齐范围。");
            if (Math.Abs(delta) > 1e-8) updates.Add(item.Id, Shift(item, horizontal ? delta : 0, horizontal ? 0 : delta));
        }
    }

    private static SlideObject Shift(SlideObject item, double x, double y) =>
        item with { Bounds = item.Bounds with { X = item.Bounds.X + x, Y = item.Bounds.Y + y } };
}
