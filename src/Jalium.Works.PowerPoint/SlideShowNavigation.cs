using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal sealed class SlideShowNavigation
{
    private const int MaximumHistory = 2_000;
    private readonly ImmutableArray<Slide> _slides;
    private readonly LinkedList<int> _history = [];

    internal SlideShowNavigation(ImmutableArray<Slide> slides, int selected)
    {
        _slides = slides;
        Visible = Enumerable.Range(0, slides.Length).Where(index => !slides[index].Hidden).ToImmutableArray();
        if (Visible.IsEmpty) throw new ArgumentException("演示文稿没有可放映的幻灯片。", nameof(slides));
        Current = Visible.FirstOrDefault(index => index >= selected, Visible[^1]);
    }

    internal ImmutableArray<int> Visible { get; }
    internal int Current { get; private set; }
    internal int VisibleSlot => Visible.BinarySearch(Current);
    internal int Next
    {
        get { int slot = VisibleSlot; int next = slot >= 0 ? slot + 1 : ~slot; return next < Visible.Length ? Visible[next] : -1; }
    }
    private int Previous
    {
        get { int slot = VisibleSlot; int previous = (slot >= 0 ? slot : ~slot) - 1; return previous >= 0 ? Visible[previous] : -1; }
    }
    internal bool CanBack => _history.Count > 0 || Previous >= 0;

    internal bool Visit(int index)
    {
        if (index == Current || (uint)index >= (uint)_slides.Length) return false;
        if (_history.Count == MaximumHistory) _history.RemoveFirst();
        _history.AddLast(Current);
        Current = index;
        return true;
    }

    internal bool Back()
    {
        if (ReturnToVisited()) return true;
        int previous = Previous;
        if (previous < 0) return false;
        Current = previous;
        return true;
    }

    internal bool Follow(SlideAction action) => action.Kind switch
    {
        SlideActionKind.Slide when action.TargetSlideId is { } target => Visit(IndexOf(target)),
        SlideActionKind.Next => Visit(Next),
        SlideActionKind.Previous => Visit(Previous),
        SlideActionKind.First => Visit(Visible[0]),
        SlideActionKind.Last => Visit(Visible[^1]),
        SlideActionKind.LastViewed => ReturnToVisited(),
        _ => false
    };

    private bool ReturnToVisited()
    {
        if (_history.Last is not { } last) return false;
        Current = last.Value;
        _history.RemoveLast();
        return true;
    }

    private int IndexOf(Guid id)
    {
        for (int index = 0; index < _slides.Length; index++)
            if (_slides[index].Id == id) return index;
        return -1;
    }
}
