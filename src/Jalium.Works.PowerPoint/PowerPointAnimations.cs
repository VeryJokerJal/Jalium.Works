using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>A temporary displacement in points, size factors and clockwise angle around an object's center.</summary>
public readonly record struct SlideAnimationTransform(double OffsetX, double OffsetY, double ScaleX, double ScaleY, double RotationDegrees)
{
    public static SlideAnimationTransform Identity { get; } = new(0, 0, 1, 1, 0);
}

/// <summary>Opacity and geometry of a paragraph, a series or a background at one instant.</summary>
public readonly record struct SlideAnimationPartFrame(double Opacity, SlideAnimationTransform Transform)
{
    public static SlideAnimationPartFrame Identity { get; } = new(1, SlideAnimationTransform.Identity);
}

/// <summary>The transient object appearance and timing status at one instant on a slide.</summary>
public sealed record SlideAnimationFrame(ImmutableDictionary<Guid, double> Opacities, int RemainingClicks,
    long? CompletionTime, long? NextChangeAt, bool IsInterpolating)
{
    public ImmutableDictionary<Guid, SlideAnimationTransform> Transforms { get; init; } =
        ImmutableDictionary<Guid, SlideAnimationTransform>.Empty;
    public ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>> Parts { get; init; } =
        ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>.Empty;
}

public static partial class PowerPointSdk
{
    public static ImmutableArray<SlideAnimation> GetAnimations(WorksSession session, Guid slideId, long? revision = null) =>
        AnimationSlide(GetDocument(session, revision), slideId).Animations;

    public static EditResult SetAnimations(WorksSession session, Guid slideId, ImmutableArray<SlideAnimation> animations,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument)
            throw new ArgumentException("仅演示文稿支持动画。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.animations",
            [new SetSlideAnimations(slideId, animations)]));
    }

    /// <summary>Appends an editable text or chart build. All parts inherit the prototype's effect and timing.</summary>
    public static EditResult AddAnimationBuild(WorksSession session, Guid slideId, SlideAnimation prototype,
        SlideAnimationPartKind parts, bool animateBackground = false, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(prototype);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("仅演示文稿支持动画。", nameof(session));
        var slide = AnimationSlide(deck, slideId);
        var shape = SlideObjectTree.All(slide.Objects).FirstOrDefault(item => item.Id == prototype.ObjectId)
            ?? throw new ArgumentException("找不到动画所指的对象。", nameof(prototype));
        var additions = BuildAnimationEffects(shape, prototype, parts, animateBackground);
        if (additions.IsEmpty) throw new ArgumentException("该对象没有可逐段或逐系列播放的内容。", nameof(parts));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.animation.build",
            [new SetSlideAnimations(slideId, slide.Animations.AddRange(additions))]));
    }

    internal static ImmutableArray<SlideAnimation> BuildAnimationEffects(SlideObject shape, SlideAnimation prototype,
        SlideAnimationPartKind parts, bool animateBackground) => [.. SlideAnimations.BuildParts(shape, parts, animateBackground)
        .Select(part => prototype with { Id = Guid.NewGuid(), ObjectId = shape.Id, Part = part })];

    /// <summary>Evaluates a slide at the given elapsed time using previously accepted click timestamps.</summary>
    public static SlideAnimationFrame EvaluateAnimations(WorksSession session, Guid slideId, long elapsedMilliseconds,
        ImmutableArray<long> clickTimes = default, long? revision = null) =>
        EvaluateAnimationsWithTriggers(session, slideId, elapsedMilliseconds, [], clickTimes, revision);

    /// <summary>Evaluates the main sequence and the independent sequences started by object clicks.</summary>
    public static SlideAnimationFrame EvaluateAnimationsWithTriggers(WorksSession session, Guid slideId, long elapsedMilliseconds,
        ImmutableArray<SlideAnimationObjectClick> objectClicks, ImmutableArray<long> clickTimes = default, long? revision = null)
    {
        var deck = GetDocument(session, revision);
        var slide = AnimationSlide(deck, slideId);
        if (elapsedMilliseconds < 0) throw new ArgumentOutOfRangeException(nameof(elapsedMilliseconds));
        var plan = new SlideAnimationPlan(slide, deck.Width, deck.Height);
        if (clickTimes.IsDefault) clickTimes = [];
        if (clickTimes.Length > plan.ClickCount) throw new ArgumentException("单击记录多于此页的触发组。", nameof(clickTimes));
        for (int index = 0; index < clickTimes.Length; index++)
        {
            if (clickTimes[index] < plan.NextClickAt(clickTimes.AsSpan(0, index)) ||
                clickTimes[index] > long.MaxValue - SlideAnimationPlan.MaximumTimelineLength)
                throw new ArgumentException("单击时间须在上一组结束后，且在时间预算内。", nameof(clickTimes));
        }
        ImmutableArray<SlideObjectAnimationCue> objectCues;
        try { objectCues = plan.ReadObjectClicks(objectClicks); }
        catch (InvalidDataException error) { throw new ArgumentException(error.Message, nameof(objectClicks), error); }
        return plan.Evaluate(elapsedMilliseconds, clickTimes.AsSpan(), objectCues: objectCues.AsSpan());
    }

    private static Slide AnimationSlide(PresentationDocument deck, Guid slideId) =>
        deck.Slides.FirstOrDefault(item => item.Id == slideId)
        ?? throw new ArgumentException("找不到动画所在的幻灯片。", nameof(slideId));
}

internal sealed class SlideAnimationPlan
{
    internal const long MaximumTimelineLength = (SlideAnimations.MaximumDelay + 2L * SlideAnimations.MaximumDuration *
        SlideAnimations.MaximumRepeats) * SlideAnimations.MaximumEffects;

    private static readonly SlideAnimationFrame EmptyFrame = new(ImmutableDictionary<Guid, double>.Empty, 0, 0, null, false);
    private readonly ImmutableArray<SlideAnimationStep> _steps;
    private readonly ImmutableArray<SlideAnimationSequence> _objectSequences;
    private readonly SlideObjectAnimationSchedule _objectSchedule;
    private readonly ImmutableDictionary<Guid, double> _initial;
    private readonly Dictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>> _initialParts;
    private readonly Dictionary<Guid, MotionPathPlan> _paths = [];
    private readonly Dictionary<Guid, SlideMotionPoint> _flyOffsets = [];
    private readonly long[] _groupEnds;

    internal SlideAnimationPlan(Slide slide, double width, double height)
    {
        var sequences = SlideAnimations.Sequences(slide.Animations).ToImmutableArray();
        var main = sequences.FirstOrDefault(sequence => sequence.TriggerObjectId is null);
        _steps = main.Steps.IsDefault ? [] : main.Steps;
        _objectSequences = [.. sequences.Where(sequence => sequence.TriggerObjectId.HasValue)];
        _objectSchedule = new(_objectSequences);
        var bounds = slide.Animations.Any(effect => SlideAnimations.IsFly(effect.Kind))
            ? SlideObjectTree.Project(PowerPointSdk.FitTextFrames(slide).Objects, includeGroups: true)
                .ToDictionary(item => item.Id, FlyBounds) : null;
        ClickCount = main.ClickCount;
        _groupEnds = main.GroupEnds();
        var initial = ImmutableDictionary.CreateBuilder<Guid, double>();
        var initialParts = new Dictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>.Builder>();
        foreach (var step in sequences.SelectMany(sequence => sequence.Steps))
        {
            var effect = step.Effect;
            if (effect.Part is { } part)
            {
                if (!initialParts.TryGetValue(effect.ObjectId, out var owner))
                    initialParts.Add(effect.ObjectId, owner = ImmutableDictionary.CreateBuilder<SlideAnimationPart, SlideAnimationPartFrame>());
                if (SlideAnimations.IsEntrance(effect.Kind) || SlideAnimations.IsExit(effect.Kind))
                    owner.TryAdd(part, new(SlideAnimations.IsEntrance(effect.Kind) ? 0 : 1, SlideAnimationTransform.Identity));
            }
            else if (SlideAnimations.IsEntrance(effect.Kind) || SlideAnimations.IsExit(effect.Kind))
                initial.TryAdd(effect.ObjectId, SlideAnimations.IsEntrance(effect.Kind) ? 0 : 1);
            if (effect.Path is { } path) _paths.Add(effect.Id, new(path, width, height));
            if (SlideAnimations.IsFly(effect.Kind) && bounds!.TryGetValue(effect.ObjectId, out var frame))
                _flyOffsets.Add(effect.Id, FlyOffset(effect.Direction, frame, width, height));
        }
        _initial = initial.ToImmutable();
        _initialParts = initialParts.ToDictionary(entry => entry.Key, entry => entry.Value.ToImmutable());
    }

    internal int ClickCount { get; }
    internal long NextClickAt(ReadOnlySpan<long> clicks) => (clicks.IsEmpty ? 0 : clicks[^1]) + _groupEnds[clicks.Length];

    internal long? CompletionTime(ReadOnlySpan<long> clicks, ReadOnlySpan<SlideObjectAnimationCue> objectCues = default)
    {
        if (clicks.Length != ClickCount) return null;
        long end = NextClickAt(clicks);
        foreach (var cue in objectCues) end = Math.Max(end, cue.End);
        return end;
    }

    internal bool HasObjectTrigger(Guid id) => _objectSchedule.HasTrigger(id);

    internal bool TryObjectClick(SlideAnimationObjectClick click, Dictionary<Guid, SlideObjectAnimationCue> last,
        out SlideObjectAnimationCue cue) => _objectSchedule.TryAccept(click, last, out cue);

    internal ImmutableArray<SlideObjectAnimationCue> ReadObjectClicks(ImmutableArray<SlideAnimationObjectClick> clicks) =>
        _objectSchedule.Read(clicks);

    internal SlideAnimationFrame Evaluate(long elapsed, ReadOnlySpan<long> clicks, bool reduceMotion = false,
        ReadOnlySpan<SlideObjectAnimationCue> objectCues = default)
    {
        if (_steps.IsEmpty && _objectSequences.IsEmpty) return EmptyFrame;
        int activeClicks = 0;
        while (activeClicks < clicks.Length && clicks[activeClicks] <= elapsed) activeClicks++;
        var opacities = _initial.ToBuilder();
        var parts = _initialParts.ToDictionary(entry => entry.Key, entry => entry.Value.ToBuilder());
        ImmutableDictionary<Guid, SlideAnimationTransform>.Builder? transforms = null;
        long? next = null;
        bool interpolating = false;
        List<(SlideAnimationStep Step, long Start)>? ordered = objectCues.IsEmpty ? null : new(_steps.Length);
        foreach (var step in _steps)
        {
            if (step.ClickGroup > activeClicks) break;
            long anchor = step.ClickGroup == 0 ? 0 : clicks[step.ClickGroup - 1];
            if (ordered is null) Apply(step, anchor + step.Start);
            else ordered.Add((step, anchor + step.Start));
        }
        if (ordered is not null)
        {
            next = AddObjectSteps(elapsed, objectCues, ordered, next);
            foreach (var item in ordered.OrderBy(item => item.Start))
                Apply(item.Step, item.Start);
        }
        if (activeClicks < clicks.Length) next = Minimum(next, clicks[activeClicks]);
        return new(opacities.ToImmutable(), ClickCount - activeClicks, CompletionTime(clicks, objectCues), next, interpolating)
        {
            Transforms = transforms?.ToImmutable() ?? ImmutableDictionary<Guid, SlideAnimationTransform>.Empty,
            Parts = parts.Where(entry => entry.Value.Count != 0).ToImmutableDictionary(entry => entry.Key, entry => entry.Value.ToImmutable())
        };

        void Apply(SlideAnimationStep step, long start)
        {
            long end = start + (step.End - step.Start);
            var effect = step.Effect;
            if (elapsed < start)
            {
                next = Minimum(next, start);
                return;
            }
            bool active = !reduceMotion && SlideAnimations.IsTimed(effect.Kind) && elapsed < end;
            double progress = effect.AutoReverse ? 0 : 1;
            if (active)
            {
                long length = effect.DurationMilliseconds;
                long phase = (elapsed - start) % (effect.AutoReverse ? 2L * length : length);
                progress = (double)Math.Min(phase, 2 * length - phase) / length;
                progress = effect.Easing?.Map(progress) ?? progress;
                interpolating = true;
                next = Minimum(next, end);
            }

            var target = effect.ObjectId;
            var part = effect.Part;
            var owner = part is not null ? parts[target] : null;
            switch (effect.Kind)
            {
                case SlideAnimationKind.Appear:
                case SlideAnimationKind.FadeIn:
                    WriteOpacity(progress);
                    break;
                case SlideAnimationKind.Disappear:
                case SlideAnimationKind.FadeOut:
                    WriteOpacity(1 - progress);
                    break;
                case SlideAnimationKind.FlyIn:
                case SlideAnimationKind.FlyOut:
                    bool entrance = SlideAnimations.IsEntrance(effect.Kind);
                    WriteOpacity(active || entrance != effect.AutoReverse ? 1 : 0);
                    var edge = _flyOffsets.GetValueOrDefault(effect.Id);
                    double distance = entrance ? 1 - progress : progress;
                    Move(new(edge.X * distance, edge.Y * distance));
                    break;
                case SlideAnimationKind.MotionPath:
                    Move(_paths[effect.Id].At(progress));
                    break;
                case SlideAnimationKind.Spin:
                    WriteTransform(Current() with { RotationDegrees = (effect.RotationDegrees ?? SlideAnimations.DefaultRotation) * progress });
                    break;
                case SlideAnimationKind.GrowShrink:
                    double x = effect.Scale?.X ?? SlideAnimations.DefaultScale;
                    double y = effect.Scale?.Y ?? SlideAnimations.DefaultScale;
                    WriteTransform(Current() with { ScaleX = 1 + (x - 1) * progress, ScaleY = 1 + (y - 1) * progress });
                    break;
            }

            SlideAnimationPartFrame CurrentPart() => owner!.GetValueOrDefault(part!.Value, SlideAnimationPartFrame.Identity);
            SlideAnimationTransform Current() => part is not null ? CurrentPart().Transform :
                transforms?.GetValueOrDefault(target, SlideAnimationTransform.Identity) ?? SlideAnimationTransform.Identity;
            void WriteOpacity(double opacity)
            {
                if (part is { } key) owner![key] = CurrentPart() with { Opacity = opacity };
                else opacities[target] = opacity;
            }
            void WriteTransform(SlideAnimationTransform pose)
            {
                if (part is { } key) owner![key] = CurrentPart() with { Transform = pose };
                else if (pose == SlideAnimationTransform.Identity) transforms?.Remove(target);
                else (transforms ??= ImmutableDictionary.CreateBuilder<Guid, SlideAnimationTransform>())[target] = pose;
            }
            void Move(SlideMotionPoint position) => WriteTransform(Current() with { OffsetX = position.X, OffsetY = position.Y });
        }
    }

    private long? AddObjectSteps(long elapsed, ReadOnlySpan<SlideObjectAnimationCue> cues,
        List<(SlideAnimationStep Step, long Start)> active, long? next)
    {
        var byGroup = new Dictionary<(Guid ObjectId, int Group), List<long>>();
        foreach (var cue in cues)
        {
            var key = (cue.Click.ObjectId, cue.Group);
            if (!byGroup.TryGetValue(key, out var times)) byGroup.Add(key, times = []);
            times.Add(cue.Click.ElapsedMilliseconds);
        }
        foreach (var sequence in _objectSequences)
        {
            var id = sequence.TriggerObjectId!.Value;
            foreach (var step in sequence.Steps)
            {
                if (!byGroup.TryGetValue((id, step.ClickGroup), out var times)) continue;
                // The latest started instance supersedes this effect's previous held state.
                int index = times.BinarySearch(elapsed - step.Start);
                if (index < 0) index = ~index - 1;
                if (index >= 0) active.Add((step, times[index] + step.Start));
                if (index + 1 < times.Count) next = Minimum(next, times[index + 1] + step.Start);
            }
        }
        return next;
    }

    private static LogicalBounds FlyBounds(SlideObject item)
    {
        var bounds = item.Bounds;
        double radians = item.Rotation * Math.PI / 180;
        double cosine = Math.Abs(Math.Cos(radians)), sine = Math.Abs(Math.Sin(radians));
        double width = bounds.Width * cosine + bounds.Height * sine, height = bounds.Width * sine + bounds.Height * cosine;
        return new(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height);
    }

    private static SlideMotionPoint FlyOffset(SlideAnimationDirection direction, LogicalBounds bounds, double width, double height)
    {
        double x = direction switch
        {
            SlideAnimationDirection.Left or SlideAnimationDirection.TopLeft or SlideAnimationDirection.BottomLeft => -bounds.X - bounds.Width,
            SlideAnimationDirection.Right or SlideAnimationDirection.TopRight or SlideAnimationDirection.BottomRight => width - bounds.X,
            _ => 0
        };
        double y = direction switch
        {
            SlideAnimationDirection.Top or SlideAnimationDirection.TopRight or SlideAnimationDirection.TopLeft => -bounds.Y - bounds.Height,
            SlideAnimationDirection.Bottom or SlideAnimationDirection.BottomRight or SlideAnimationDirection.BottomLeft => height - bounds.Y,
            _ => 0
        };
        return new(x, y);
    }

    private static long Minimum(long? previous, long value) => previous is { } earlier ? Math.Min(earlier, value) : value;
}
