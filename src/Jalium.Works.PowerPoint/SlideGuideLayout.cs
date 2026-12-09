using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal readonly record struct SlideGuidePosition(double Value, bool Occupied);

/// <summary>Resolves guide gestures in slide points and stores them at native DrawingML precision.</summary>
internal sealed class SlideGuideLayout
{
    private readonly SlideViewSettings _view;
    private readonly int _last;
    private readonly double _grid, _tolerance;
    private readonly HashSet<int> _occupied;
    private readonly double[] _objectAnchors;

    internal SlideGuideLayout(Slide slide, SlideViewSettings view, SlideGuideOrientation orientation, double extent, Guid guideId, double tolerance)
    {
        _view = view;
        _last = (int)Math.Floor(extent * 8);
        _grid = orientation == SlideGuideOrientation.Vertical ? view.GridWidth : view.GridHeight;
        _tolerance = tolerance;
        _occupied = view.Guides.Where(guide => guide.Id != guideId && guide.Orientation == orientation)
            .Select(guide => SlideViewSettings.NativeCoordinate(guide.Position)).ToHashSet();
        var anchors = new SortedSet<double>();
        if (view.SnapToObjects)
            foreach (var item in slide.Objects)
            {
                if (item.Hidden) continue;
                var bounds = SlideObjectLayout.Outline(item);
                double start = orientation == SlideGuideOrientation.Vertical ? bounds.X : bounds.Y;
                double size = orientation == SlideGuideOrientation.Vertical ? bounds.Width : bounds.Height;
                Add(start);
                Add(start + size / 2);
                Add(start + size);
            }
        _objectAnchors = [.. anchors];

        void Add(double position)
        {
            if (position < 0 || !double.IsFinite(position) || position > extent) return;
            int coordinate = Coordinate(position);
            if (!_occupied.Contains(coordinate)) anchors.Add(coordinate / 8d);
        }
    }

    internal SlideGuidePosition Resolve(double position, bool bypassSnapping)
    {
        position = Math.Clamp(position, 0, _last / 8d);
        if (!bypassSnapping)
        {
            double? anchor = SlideSnapLayout.NearestCoordinate(_objectAnchors, position, _tolerance);
            position = anchor ?? (_view.SnapToGrid ? Math.Round(position / _grid, MidpointRounding.AwayFromZero) * _grid : position);
        }
        int coordinate = Coordinate(position);
        return new(coordinate / 8d, _occupied.Contains(coordinate));
    }

    internal SlideGuidePosition Nudge(double position, int direction, bool largeStep, bool bypassSnapping)
    {
        int steps = largeStep ? 10 : 1;
        double proposed = position + steps * direction;
        if (!bypassSnapping && _view.SnapToGrid)
        {
            double slot = position / _grid;
            proposed = (direction > 0 ? Math.Floor(slot + 1e-8) + steps : Math.Ceiling(slot - 1e-8) - steps) * _grid;
        }
        var snapped = Resolve(proposed, bypassSnapping);
        if ((snapped.Value - position) * direction > 0) return snapped;
        var free = Resolve(proposed, bypassSnapping: true);
        return (free.Value - position) * direction > 0 ? free : new(position, Occupied: false);
    }

    internal static SlideViewSettings SetGuide(SlideViewSettings view, SlideGuide guide)
    {
        guide = guide with { Position = SlideViewSettings.NativeCoordinate(guide.Position) / 8d };
        var previous = Find(view, guide.Id);
        return view with { Guides = previous is null ? view.Guides.Add(guide) : view.Guides.Replace(previous, guide), ShowGuides = true };
    }

    internal static SlideGuide? Find(SlideViewSettings view, Guid id) => view.Guides.FirstOrDefault(guide => guide.Id == id);

    internal static SlideViewSettings RemoveGuide(SlideViewSettings view, Guid id) =>
        Find(view, id) is { } guide ? view with { Guides = view.Guides.Remove(guide) } : view;

    private int Coordinate(double position) => Math.Clamp(SlideViewSettings.NativeCoordinate(position), 0, _last);
}
