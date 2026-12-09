using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal sealed class SlideShowTimeline
{
    private static readonly SlideTransition Default = new();
    private readonly ImmutableArray<Slide> _slides;
    private readonly bool _rehearsing;
    private readonly double _width, _height;
    private readonly long[] _clicks = new long[SlideAnimations.MaximumEffects];
    private readonly List<SlideObjectAnimationCue> _objectCues = [];
    private readonly Dictionary<Guid, SlideObjectAnimationCue> _lastObjectCues = [];
    private int _recordedObjectIndex;
    private SlideAnimationPlan _animations;
    private int _clickCount;
    internal int Outgoing { get; private set; } = -1;
    internal ImmutableDictionary<Guid, double> OutgoingOpacity { get; private set; } = ImmutableDictionary<Guid, double>.Empty;
    internal ImmutableDictionary<Guid, SlideAnimationTransform> OutgoingTransforms { get; private set; } =
        ImmutableDictionary<Guid, SlideAnimationTransform>.Empty;
    internal ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? OutgoingParts { get; private set; }
    private long _enteredAt;
    private long _effectDuration;
    private SlideZoomTravel? _zoom;
    private double _zoomStart;

    internal SlideShowTimeline(ImmutableArray<Slide> slides, int selected, bool rehearsing = false,
        ImmutableArray<PresentationCustomShow> shows = default, Guid? initialShow = null,
        ImmutableArray<PresentationSection> sections = default, double width = 960, double height = 540)
    {
        _slides = slides;
        _rehearsing = rehearsing;
        _width = width;
        _height = height;
        Navigation = new(slides, selected, shows, initialShow, sections);
        var current = slides[Navigation.Current];
        Settings = current.Transition ?? Default;
        _animations = new(current, width, height);
    }

    internal SlideShowNavigation Navigation { get; }
    internal SlideTransition Settings { get; private set; }
    private long EffectEndsAt => _enteredAt + _effectDuration;
    internal long? AdvanceAt => !_rehearsing && Settings.AdvanceAfterMilliseconds is { } delay && Navigation.Next >= 0 &&
        RecordedObjectClickAt is null && _animations.CompletionTime(Clicks, ObjectCues) is { } duration ? EffectEndsAt + duration + delay : null;
    internal bool IsAnimating(long now) => Outgoing >= 0 && (_zoom is not null || Settings.Kind != SlideTransitionKind.Cut) && now < EffectEndsAt;
    internal double Progress(long now) => IsAnimating(now) ? Math.Clamp((double)(now - _enteredAt) / _effectDuration, 0, 1) : 1;

    internal SlideZoomFrame? ZoomFrame(long now)
    {
        if (_zoom is not { } travel) return null;
        double progress = Progress(now);
        double eased = progress * progress * (3 - 2 * progress);
        double finish = travel.Returning ? 0 : 1;
        return new(travel, _zoomStart + (finish - _zoomStart) * eased);
    }

    private ReadOnlySpan<long> Clicks => _clicks.AsSpan(0, _clickCount);
    private ReadOnlySpan<SlideObjectAnimationCue> ObjectCues => CollectionsMarshal.AsSpan(_objectCues);
    internal SlideAnimationFrame Frame(long now, bool reduceMotion = false) =>
        _animations.Evaluate(now < EffectEndsAt ? -1 : now - EffectEndsAt, Clicks, reduceMotion, ObjectCues);
    internal long? NextFrameAt(SlideAnimationFrame frame)
    {
        long? scheduled = frame.NextChangeAt is { } relative ? EffectEndsAt + relative : null;
        if (RecordedClickAt is { } recorded) scheduled = Math.Min(recorded, scheduled ?? recorded);
        if (RecordedObjectClickAt is { } trigger) scheduled = Math.Min(trigger, scheduled ?? trigger);
        return scheduled;
    }

    private long? RecordedClickAt => !_rehearsing && _slides[Navigation.Current].Rehearsal is { } take &&
        _clickCount < take.AnimationClicks.Length ? EffectEndsAt + Math.Max(take.AnimationClicks[_clickCount],
            _animations.NextClickAt(Clicks)) : null;

    private SlideAnimationObjectClick? RecordedObjectClick => !_rehearsing && _slides[Navigation.Current].Rehearsal is { } take &&
        !take.ObjectClicks.IsDefaultOrEmpty && _recordedObjectIndex < take.ObjectClicks.Length ? take.ObjectClicks[_recordedObjectIndex] : null;
    private long? RecordedObjectClickAt => RecordedObjectClick is { } click ? EffectEndsAt + click.ElapsedMilliseconds : null;

    internal long RehearsalElapsed(long now) => Math.Max(0, now - EffectEndsAt);

    internal SlideRehearsal CaptureRehearsal(long now)
    {
        long elapsed = Math.Max(1, RehearsalElapsed(now));
        if (elapsed > SlideTransition.MaximumAdvanceMilliseconds)
            throw new InvalidDataException("排练计时超出支持范围。");
        var captured = ImmutableArray.CreateBuilder<uint>(_clickCount);
        foreach (var click in Clicks)
            captured.Add((uint)click);
        var take = new SlideRehearsal((uint)elapsed, captured.MoveToImmutable())
        {
            ObjectClicks = _objectCues.Count == 0 ? default : [.. _objectCues.Select(cue => cue.Click)]
        };
        _ = take.AdvanceDelay(_slides[Navigation.Current].Animations);
        return take;
    }

    internal bool TryAnimationStep(long now)
    {
        if (_clickCount == _animations.ClickCount) return false;
        if (now >= EffectEndsAt + _animations.NextClickAt(Clicks))
            _clicks[_clickCount++] = now - EffectEndsAt;
        return true;
    }

    internal bool HasObjectAnimationTrigger(Guid id) => _animations.HasObjectTrigger(id);

    internal bool TryObjectAnimation(Guid id, long now) => AcceptObjectClick(new(id, now - EffectEndsAt));

    private bool AcceptObjectClick(SlideAnimationObjectClick click)
    {
        if (_objectCues.Count >= SlideAnimations.MaximumObjectClicks ||
            !_animations.TryObjectClick(click, _lastObjectCues, out var cue)) return false;
        _objectCues.Add(cue);
        return true;
    }

    internal void Replay(long now)
    {
        Outgoing = -1;
        OutgoingOpacity = ImmutableDictionary<Guid, double>.Empty;
        OutgoingTransforms = ImmutableDictionary<Guid, SlideAnimationTransform>.Empty;
        OutgoingParts = null;
        _enteredAt = now;
        _effectDuration = 0;
        _zoom = null;
        ResetAnimationClicks();
    }

    internal bool Click(long now) => Settings.AdvanceOnClick && !IsAnimating(now) && Next(now);

    internal bool Next(long now)
    {
        int previous = Navigation.Current;
        return Move(Navigation.Advance(), previous, now);
    }

    internal bool VisitSlot(int slot, long now)
    {
        int previous = Navigation.Current;
        return Move(Navigation.VisitSlot(slot), previous, now);
    }

    internal bool Visit(int index, long now)
    {
        int previous = Navigation.Current;
        return Move(Navigation.Visit(index), previous, now);
    }

    internal bool Back(long now)
    {
        int previous = Navigation.Current;
        return Move(Navigation.Back(), previous, now);
    }

    internal bool Follow(SlideAction action, long now, SlideZoomOrigin? origin = null)
    {
        int previous = Navigation.Current;
        return Move(Navigation.Follow(action, origin), previous, now);
    }

    internal bool Advance(long now)
    {
        bool moved = false;
        while (true)
        {
            while (RecordedClickAt is { } cue && cue <= now)
                _clicks[_clickCount++] = cue - EffectEndsAt;
            while (RecordedObjectClick is { } trigger && EffectEndsAt + trigger.ElapsedMilliseconds <= now)
            {
                _recordedObjectIndex++;
                AcceptObjectClick(trigger);
            }
            if (AdvanceAt is not { } deadline || deadline > now || !Next(deadline))
                return moved;
            moved = true;
        }
    }

    private bool Move(bool moved, int previous, long now)
    {
        if (!moved) return false;
        var outgoing = Frame(now);
        OutgoingOpacity = outgoing.Opacities;
        OutgoingTransforms = outgoing.Transforms;
        OutgoingParts = outgoing.Parts.IsEmpty ? null : outgoing.Parts;
        var previousZoom = ZoomFrame(now);
        bool reverses = IsAnimating(now) && Outgoing == Navigation.Current;
        Outgoing = previous;
        _enteredAt = now;
        ResetAnimationClicks();
        var current = _slides[Navigation.Current];
        Settings = current.Transition ?? Default;
        _effectDuration = Settings.DurationMilliseconds;
        _zoom = null;
        if (Navigation.LastZoomTravel is { Origin.Duration: { } duration } travel)
        {
            _zoom = travel;
            _zoomStart = travel.Returning ? 1 : 0;
            if (reverses && previousZoom is { } running && running.Travel.Origin == travel.Origin &&
                running.Travel.Returning != travel.Returning)
                _zoomStart = running.Amount;
            _effectDuration = (long)Math.Round(duration * (travel.Returning ? _zoomStart : 1 - _zoomStart));
        }
        _animations = new(current, _width, _height);
        return true;
    }

    private void ResetAnimationClicks()
    {
        _clickCount = _recordedObjectIndex = 0;
        _objectCues.Clear();
        _lastObjectCues.Clear();
    }
}
