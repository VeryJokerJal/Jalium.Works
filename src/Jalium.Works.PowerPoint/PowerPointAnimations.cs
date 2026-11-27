using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>The transient object opacities and timing status at one instant on a slide.</summary>
public sealed record SlideAnimationFrame(ImmutableDictionary<Guid, double> Opacities, int RemainingClicks,
    long? CompletionTime, long? NextChangeAt, bool IsInterpolating);

public static partial class PowerPointSdk
{
    public static ImmutableArray<SlideAnimation> GetAnimations(WorksSession session, Guid slideId, long? revision = null) =>
        AnimationSlide(session, slideId, revision).Animations;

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

    /// <summary>Evaluates a slide at the given elapsed time using previously accepted click timestamps.</summary>
    public static SlideAnimationFrame EvaluateAnimations(WorksSession session, Guid slideId, long elapsedMilliseconds,
        ImmutableArray<long> clickTimes = default, long? revision = null)
    {
        var slide = AnimationSlide(session, slideId, revision);
        if (elapsedMilliseconds < 0) throw new ArgumentOutOfRangeException(nameof(elapsedMilliseconds));
        var plan = new SlideAnimationPlan(slide.Animations);
        if (clickTimes.IsDefault) clickTimes = [];
        if (clickTimes.Length > plan.ClickCount) throw new ArgumentException("单击记录多于此页的触发组。", nameof(clickTimes));
        for (int index = 0; index < clickTimes.Length; index++)
        {
            if (clickTimes[index] < plan.NextClickAt(clickTimes.AsSpan(0, index)) ||
                clickTimes[index] > long.MaxValue - SlideAnimationPlan.MaximumTimelineLength)
                throw new ArgumentException("单击时间须在上一组结束后，且在时间预算内。", nameof(clickTimes));
        }
        return plan.Evaluate(elapsedMilliseconds, clickTimes.AsSpan());
    }

    private static Slide AnimationSlide(WorksSession session, Guid slideId, long? revision) =>
        GetDocument(session, revision).Slides.FirstOrDefault(item => item.Id == slideId)
        ?? throw new ArgumentException("找不到动画所在的幻灯片。", nameof(slideId));
}

internal sealed class SlideAnimationPlan
{
    internal const long MaximumTimelineLength = (SlideAnimations.MaximumDelay + 2L * SlideAnimations.MaximumDuration *
        SlideAnimations.MaximumRepeats) * SlideAnimations.MaximumEffects;

    private static readonly SlideAnimationFrame EmptyFrame = new(ImmutableDictionary<Guid, double>.Empty, 0, 0, null, false);
    private readonly ImmutableArray<SlideAnimationStep> _steps;
    private readonly ImmutableDictionary<Guid, double> _initial;
    private readonly long[] _groupEnds;

    internal SlideAnimationPlan(ImmutableArray<SlideAnimation> effects)
    {
        _steps = SlideAnimations.Schedule(effects);
        ClickCount = _steps.IsEmpty ? 0 : _steps[^1].ClickGroup;
        _groupEnds = new long[ClickCount + 1];
        var initial = ImmutableDictionary.CreateBuilder<Guid, double>();
        foreach (var step in _steps)
        {
            _groupEnds[step.ClickGroup] = Math.Max(_groupEnds[step.ClickGroup], step.End);
            initial.TryAdd(step.Effect.ObjectId, SlideAnimations.IsEntrance(step.Effect.Kind) ? 0 : 1);
        }
        _initial = initial.ToImmutable();
    }

    internal int ClickCount { get; }
    internal long NextClickAt(ReadOnlySpan<long> clicks) => (clicks.IsEmpty ? 0 : clicks[^1]) + _groupEnds[clicks.Length];

    internal long? CompletionTime(ReadOnlySpan<long> clicks) => clicks.Length == ClickCount ? NextClickAt(clicks) : null;

    internal SlideAnimationFrame Evaluate(long elapsed, ReadOnlySpan<long> clicks, bool reduceMotion = false)
    {
        if (_steps.IsEmpty) return EmptyFrame;
        int activeClicks = 0;
        while (activeClicks < clicks.Length && clicks[activeClicks] <= elapsed) activeClicks++;
        var opacities = _initial.ToBuilder();
        long? next = null;
        bool interpolating = false;
        foreach (var step in _steps)
        {
            if (step.ClickGroup > activeClicks) break;
            long anchor = step.ClickGroup == 0 ? 0 : clicks[step.ClickGroup - 1];
            long start = anchor + step.Start, end = anchor + step.End;
            var effect = step.Effect;
            if (elapsed < start)
            {
                next = Minimum(next, start);
                continue;
            }
            bool entrance = SlideAnimations.IsEntrance(effect.Kind);
            double progress = 1;
            if (SlideAnimations.IsFade(effect.Kind))
            {
                long length = effect.DurationMilliseconds;
                if (!reduceMotion && elapsed < end)
                {
                    long phase = (elapsed - start) % (effect.AutoReverse ? 2L * length : length);
                    progress = phase <= length ? (double)phase / length : (double)(2 * length - phase) / length;
                    interpolating = true;
                    next = Minimum(next, end);
                }
                else if (effect.AutoReverse) progress = 0;
            }
            opacities[effect.ObjectId] = entrance ? progress : 1 - progress;
        }
        if (activeClicks < clicks.Length) next = Minimum(next, clicks[activeClicks]);
        return new(opacities.ToImmutable(), ClickCount - activeClicks, CompletionTime(clicks), next, interpolating);
    }

    private static long Minimum(long? previous, long value) => previous is { } earlier ? Math.Min(earlier, value) : value;
}
