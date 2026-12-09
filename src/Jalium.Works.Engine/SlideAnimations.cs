using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideAnimationKind { Appear, FadeIn, Disappear, FadeOut, FlyIn, FlyOut, Spin, GrowShrink, MotionPath }
public enum SlideAnimationTrigger { OnClick, WithPrevious, AfterPrevious }
public enum SlideAnimationDirection { Bottom, Top, Right, Left, BottomRight, BottomLeft, TopRight, TopLeft }

/// <summary>The final horizontal and vertical factors of a grow or shrink effect.</summary>
public sealed record SlideAnimationScale(double X, double Y);

/// <summary>The fractions of an effect spent speeding up and slowing down.</summary>
public sealed record SlideAnimationEasing(double Accelerate, double Decelerate)
{
    internal bool IsValid => Accelerate >= 0 && Decelerate >= 0 && Accelerate + Decelerate <= 1;

    internal double Map(double progress)
    {
        double velocity = 1 / (1 - (Accelerate + Decelerate) / 2);
        if (progress < Accelerate) return velocity * progress * progress / (2 * Accelerate);
        double tail = 1 - progress;
        if (tail < Decelerate) return 1 - velocity * tail * tail / (2 * Decelerate);
        return velocity * (progress - Accelerate / 2);
    }
}

/// <summary>One object effect in its slide's main sequence. Durations and delays are in milliseconds.</summary>
public sealed record SlideAnimation(Guid Id, Guid ObjectId, SlideAnimationKind Kind, SlideAnimationTrigger Trigger,
    uint DurationMilliseconds = 500, uint DelayMilliseconds = 0, uint RepeatCount = 1, bool AutoReverse = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SlideAnimationDirection Direction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? RotationDegrees { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideAnimationScale? Scale { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideMotionPath? Path { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideAnimationEasing? Easing { get; init; }
}

public sealed record SetSlideAnimations(Guid SlideId, ImmutableArray<SlideAnimation> Animations) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SlideId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck) throw new InvalidOperationException("当前文档不是演示文稿。");
        for (int index = 0; index < deck.Slides.Length; index++)
        {
            var slide = deck.Slides[index];
            if (slide.Id != SlideId) continue;
            SlideAnimations.Validate(Animations, slide.Objects);
            return slide.Animations.SequenceEqual(Animations) ? deck :
                deck with { Slides = deck.Slides.SetItem(index, slide with { Animations = Animations, Rehearsal = null }) };
        }
        throw new EditConflictException("动画所在页已变更。");
    }
}

internal static class SlideAnimations
{
    internal const int MaximumEffects = 512;
    internal const uint MaximumDuration = 120_000, MaximumDelay = 86_400_000, MaximumRepeats = 20;

    internal const int MaximumPathSegmentsPerSlide = 8_192;
    internal const double DefaultRotation = 360, DefaultScale = 1.5;

    internal static bool IsEntrance(SlideAnimationKind kind) => kind is SlideAnimationKind.Appear or SlideAnimationKind.FadeIn or SlideAnimationKind.FlyIn;
    internal static bool IsExit(SlideAnimationKind kind) => kind is SlideAnimationKind.Disappear or SlideAnimationKind.FadeOut or SlideAnimationKind.FlyOut;
    internal static bool IsFade(SlideAnimationKind kind) => kind is SlideAnimationKind.FadeIn or SlideAnimationKind.FadeOut;
    internal static bool IsFly(SlideAnimationKind kind) => kind is SlideAnimationKind.FlyIn or SlideAnimationKind.FlyOut;
    internal static bool IsTimed(SlideAnimationKind kind) => kind is not (SlideAnimationKind.Appear or SlideAnimationKind.Disappear);
    internal static long TotalDuration(SlideAnimation animation) =>
        (long)animation.DurationMilliseconds * animation.RepeatCount * (animation.AutoReverse ? 2 : 1);

    internal static bool IsValid(SlideAnimation animation) => animation.Id != Guid.Empty && animation.ObjectId != Guid.Empty &&
        Enum.IsDefined(animation.Kind) && Enum.IsDefined(animation.Trigger) && animation.DurationMilliseconds is >= 1 and <= MaximumDuration &&
        animation.DelayMilliseconds <= MaximumDelay && animation.RepeatCount is >= 1 and <= MaximumRepeats &&
        (IsTimed(animation.Kind) || animation is { DurationMilliseconds: 1, RepeatCount: 1, AutoReverse: false, Easing: null }) &&
        (animation.Easing is null || animation.Easing.IsValid) &&
        (IsFly(animation.Kind) ? Enum.IsDefined(animation.Direction) : animation.Direction == default) &&
        (animation.RotationDegrees is null || animation.Kind == SlideAnimationKind.Spin && animation.RotationDegrees is >= -3_600 and <= 3_600) &&
        (animation.Scale is null || animation.Kind == SlideAnimationKind.GrowShrink && animation.Scale is { X: >= .001 and <= 100, Y: >= .001 and <= 100 }) &&
        (animation.Kind == SlideAnimationKind.MotionPath ? animation.Path?.IsValid == true : animation.Path is null);

    internal static void Validate(ImmutableArray<SlideAnimation> effects, ImmutableArray<SlideObject> objects)
    {
        if (effects.IsDefault || effects.Length > MaximumEffects) throw new InvalidDataException("幻灯片动画超出支持数量。");
        if (effects.IsEmpty) return;
        var shapes = SlideObjectTree.All(objects).Select(item => item.Id).ToHashSet();
        var ids = new HashSet<Guid>();
        int segments = 0;
        foreach (var effect in effects)
        {
            if (effect is null || !IsValid(effect) || !shapes.Contains(effect.ObjectId) || !ids.Add(effect.Id))
                throw new InvalidDataException("动画效果、目标或时间设置无效。");
            segments += effect.Path?.Segments.Length ?? 0;
            if (segments > MaximumPathSegmentsPerSlide)
                throw new InvalidDataException("幻灯片的运动路径节点超出支持数量。");
        }
        if (Schedule(effects).Any(step => step.Start > int.MaxValue))
            throw new InvalidDataException("动画组超出 PPTX 支持的计时范围。");
    }

    internal static ImmutableArray<Slide> RemoveDeletedTargets(ImmutableArray<Slide> current, ImmutableArray<Slide> previous)
    {
        if (current.IsDefaultOrEmpty || !current.Any(slide => slide is { Animations.IsDefaultOrEmpty: false })) return current;
        var old = previous.ToDictionary(slide => slide.Id);
        ImmutableArray<Slide>.Builder? slides = null;
        for (int index = 0; index < current.Length; index++)
        {
            var slide = current[index];
            if (slide is null || slide.Objects.IsDefault || slide.Animations.IsDefaultOrEmpty || !old.TryGetValue(slide.Id, out var previousSlide)) continue;
            var remaining = SlideObjectTree.All(slide.Objects).Select(item => item.Id).ToHashSet();
            var removed = SlideObjectTree.All(previousSlide.Objects).Select(item => item.Id).Where(id => !remaining.Contains(id)).ToHashSet();
            if (removed.Count == 0) continue;
            var effects = slide.Animations.Where(item => item is null || !removed.Contains(item.ObjectId) ||
                !previousSlide.Animations.Contains(item)).ToImmutableArray();
            if (effects.Length != slide.Animations.Length) (slides ??= current.ToBuilder())[index] = slide with { Animations = effects };
        }
        return slides?.MoveToImmutable() ?? current;
    }

    internal static ImmutableArray<SlideAnimationStep> Schedule(ImmutableArray<SlideAnimation> effects)
    {
        int group = 0;
        long previousStart = 0, previousEnd = 0;
        var result = ImmutableArray.CreateBuilder<SlideAnimationStep>(effects.Length);
        foreach (var effect in effects)
        {
            if (effect.Trigger == SlideAnimationTrigger.OnClick)
            {
                group++;
                previousStart = previousEnd = 0;
            }
            long start = (effect.Trigger == SlideAnimationTrigger.AfterPrevious ? previousEnd : previousStart) + effect.DelayMilliseconds;
            long end = start + TotalDuration(effect);
            result.Add(new(effect, group, start, end));
            previousStart = start;
            previousEnd = end;
        }
        return result.MoveToImmutable();
    }
}

internal readonly record struct SlideAnimationStep(SlideAnimation Effect, int ClickGroup, long Start, long End);
