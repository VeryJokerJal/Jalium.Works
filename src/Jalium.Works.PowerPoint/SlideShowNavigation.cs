using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal readonly record struct SlideZoomOrigin(LogicalBounds Bounds, double Rotation, uint? Duration);
internal readonly record struct SlideZoomTravel(SlideZoomOrigin Origin, bool Returning);
internal readonly record struct SlideZoomFrame(SlideZoomTravel Travel, double Amount);

internal sealed class SlideShowNavigation
{
    private const int MaximumHistory = 2_000;
    private const int MaximumCalls = 32;
    private readonly ImmutableDictionary<Guid, int> _indices;
    private readonly Dictionary<Guid, Route> _shows;
    private readonly Dictionary<Guid, Route> _sections = [];
    private readonly LinkedList<(Position From, SlideZoomTravel? Travel)> _history = [];
    private Position _position;

    internal SlideShowNavigation(ImmutableArray<Slide> slides, int selected,
        ImmutableArray<PresentationCustomShow> shows = default, Guid? initialShow = null,
        ImmutableArray<PresentationSection> sections = default)
    {
        _indices = slides.Select((slide, index) => (slide.Id, index)).ToImmutableDictionary(item => item.Id, item => item.index);
        var all = new Route(null, [.. Enumerable.Range(0, slides.Length).Where(index => !slides[index].Hidden)]);
        _shows = new();
        if (!shows.IsDefaultOrEmpty)
            foreach (var show in shows)
                _shows.Add(show.Id, new(show.Name, ShowEntries(slides, show, _indices)));
        if (!sections.IsDefaultOrEmpty)
            foreach (var section in sections)
                _sections.Add(section.Id, new(null, [.. section.SlideIds.Select(id => _indices[id]).Where(index => !slides[index].Hidden)]));
        var route = initialShow is { } id ? _shows.GetValueOrDefault(id) : all;
        if (route is null || route.Entries.IsEmpty) throw new ArgumentException("没有可放映的幻灯片。", nameof(initialShow));
        int slot = initialShow.HasValue ? 0 : route.Entries.BinarySearch(selected);
        if (slot < 0) slot = Math.Min(~slot, route.Entries.Length - 1);
        _position = new(route, slot, route.Entries[slot], null, 0);
    }

    internal ImmutableArray<int> Visible => _position.Route.Entries;
    internal string? CustomShowName => _position.Route.Name;
    internal int Current => _position.Slide;
    internal int VisibleSlot => _position.AtEntry ? _position.Slot : ~(_position.Slot + 1);
    internal int Next => Forward()?.Slide ?? -1;
    internal bool CanBack => _history.Count > 0 || PreviousSlot >= 0;
    internal bool HasCaller => _position.Caller is not null;
    internal SlideZoomTravel? LastZoomTravel { get; private set; }

    private int PreviousSlot => _position.AtEntry ? _position.Slot - 1 : _position.Slot;

    internal bool Visit(int index) => Visit(index, null);

    private bool Visit(int index, SlideZoomTravel? travel)
    {
        if (index == Current || index < 0 || index >= _indices.Count) return false;
        int slot = Visible.IndexOf(index);
        if (slot < 0)
            slot = CustomShowName is null ? ~Visible.BinarySearch(index) - 1 : _position.Slot;
        return Record(_position with { Slot = slot, Slide = index }, travel);
    }

    internal bool VisitSlot(int slot) =>
        (uint)slot < (uint)Visible.Length && Record(_position.At(slot));

    internal bool Advance() => Forward() is { } next && Record(next,
        ReferenceEquals(next, _position.Caller) ? ReturnTravel() : null);

    internal bool Back()
    {
        if (ReturnToVisited()) return true;
        if (PreviousSlot < 0) return false;
        _position = _position.At(PreviousSlot);
        LastZoomTravel = null;
        return true;
    }

    internal bool Follow(SlideAction action, SlideZoomOrigin? origin = null) => action.Kind switch
    {
        SlideActionKind.Slide when action.TargetSlideId is { } target => Visit(_indices.GetValueOrDefault(target, -1)),
        SlideActionKind.Next => Advance(),
        SlideActionKind.Previous => VisitSlot(PreviousSlot),
        SlideActionKind.First => VisitSlot(0),
        SlideActionKind.Last => VisitSlot(Visible.Length - 1),
        SlideActionKind.LastViewed => ReturnToVisited(),
        SlideActionKind.EndShow when _position.Caller is { } caller => Record(caller, ReturnTravel()),
        SlideActionKind.Zoom when action.Zoom is { } zoom => EnterZoom(zoom, origin),
        SlideActionKind.CustomShow when action.TargetCustomShowId is { } target => EnterShow(target, action.ReturnToCaller),
        _ => false
    };

    private bool EnterZoom(SlideZoom zoom, SlideZoomOrigin? origin)
    {
        var route = zoom.TargetKind == SlideZoomTargetKind.Section ? _sections.GetValueOrDefault(zoom.TargetId) :
            _indices.TryGetValue(zoom.TargetId, out int index) ? new Route(null, [index]) : null;
        if (route is null || route.Entries.IsEmpty ||
            zoom.ReturnToParent && _position.Depth >= MaximumCalls) return false;

        var travel = origin is { } card ? new SlideZoomTravel(card, false) : (SlideZoomTravel?)null;
        if (!zoom.ReturnToParent) return Visit(route.Entries[0], travel);
        if (route.Entries[0] == Current)
        {
            if (route.Entries.Length == 1) return false;
            origin = null;
            travel = null;
        }
        return Record(new(route, 0, route.Entries[0], _position, _position.Depth + 1, origin), travel);
    }

    private SlideZoomTravel? ReturnTravel() =>
        _position.ZoomOrigin is { } origin ? new SlideZoomTravel(origin, true) : null;

    private bool EnterShow(Guid id, bool returns)
    {
        if (!_shows.TryGetValue(id, out var route) || route.Entries.IsEmpty ||
            returns && _position.Depth >= MaximumCalls) return false;
        return Record(new(route, 0, route.Entries[0], returns ? _position : null, returns ? _position.Depth + 1 : 0));
    }

    private Position? Forward()
    {
        int slot = _position.Slot + 1;
        return slot < Visible.Length ? _position.At(slot) : _position.Caller;
    }

    private bool Record(Position next, SlideZoomTravel? travel = null)
    {
        if (next == _position) return false;
        if (_history.Count == MaximumHistory) _history.RemoveFirst();
        _history.AddLast((_position, travel));
        _position = next;
        LastZoomTravel = travel;
        return true;
    }

    private bool ReturnToVisited()
    {
        if (_history.Last is not { } last) return false;
        _position = last.Value.From;
        LastZoomTravel = last.Value.Travel is { } travel ? travel with { Returning = !travel.Returning } : null;
        _history.RemoveLast();
        return true;
    }

    internal static ImmutableArray<int> ShowEntries(ImmutableArray<Slide> slides, PresentationCustomShow show, IReadOnlyDictionary<Guid, int> indices) =>
        [.. show.SlideIds.Select(id => indices[id]).Where(index => !slides[index].Hidden)];

    private sealed record Route(string? Name, ImmutableArray<int> Entries);

    private sealed record Position(Route Route, int Slot, int Slide, Position? Caller, int Depth,
        SlideZoomOrigin? ZoomOrigin = null)
    {
        internal bool AtEntry => Slot >= 0 && Route.Entries[Slot] == Slide;
        internal Position At(int slot) => this with { Slot = slot, Slide = Route.Entries[slot] };
    }
}
