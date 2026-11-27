using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum SlideAnimationKind { Appear, FadeIn, Disappear, FadeOut }
public enum SlideAnimationTrigger { OnClick, WithPrevious, AfterPrevious }

/// <summary>One object effect in its slide's main sequence. Durations and delays are in milliseconds.</summary>
public sealed record SlideAnimation(Guid Id, Guid ObjectId, SlideAnimationKind Kind, SlideAnimationTrigger Trigger,
    uint DurationMilliseconds = 500, uint DelayMilliseconds = 0, uint RepeatCount = 1, bool AutoReverse = false);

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

    internal static bool IsEntrance(SlideAnimationKind kind) => kind is SlideAnimationKind.Appear or SlideAnimationKind.FadeIn;
    internal static bool IsFade(SlideAnimationKind kind) => kind is SlideAnimationKind.FadeIn or SlideAnimationKind.FadeOut;
    internal static long TotalDuration(SlideAnimation animation) =>
        (long)animation.DurationMilliseconds * animation.RepeatCount * (animation.AutoReverse ? 2 : 1);

    internal static bool IsValid(SlideAnimation animation) => animation.Id != Guid.Empty && animation.ObjectId != Guid.Empty &&
        Enum.IsDefined(animation.Kind) && Enum.IsDefined(animation.Trigger) && animation.DurationMilliseconds is >= 1 and <= MaximumDuration &&
        animation.DelayMilliseconds <= MaximumDelay && animation.RepeatCount is >= 1 and <= MaximumRepeats &&
        (IsFade(animation.Kind) || animation is { DurationMilliseconds: 1, RepeatCount: 1, AutoReverse: false });

    internal static void Validate(ImmutableArray<SlideAnimation> effects, ImmutableArray<SlideObject> objects)
    {
        if (effects.IsDefault || effects.Length > MaximumEffects) throw new InvalidDataException("幻灯片动画超出支持数量。");
        if (effects.IsEmpty) return;
        var shapes = objects.Where(item => item is not null).Select(item => item.Id).ToHashSet();
        var ids = new HashSet<Guid>();
        foreach (var effect in effects)
            if (effect is null || !IsValid(effect) || !shapes.Contains(effect.ObjectId) || !ids.Add(effect.Id))
                throw new InvalidDataException("动画效果、目标或时间设置无效。");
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
            var remaining = slide.Objects.Where(item => item is not null).Select(item => item.Id).ToHashSet();
            var removed = previousSlide.Objects.Select(item => item.Id).Where(id => !remaining.Contains(id)).ToHashSet();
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
