using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>Elapsed slide display time and animation clicks relative to completion of its entrance transition.</summary>
public sealed record SlideRehearsal(uint DurationMilliseconds, ImmutableArray<uint> AnimationClicks)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<SlideAnimationObjectClick> ObjectClicks { get; init; }

    /// <summary>Gets the delay after the last animation, suitable for the native PPTX advance field.</summary>
    public uint AdvanceDelay(ImmutableArray<SlideAnimation> animations)
    {
        if (DurationMilliseconds is < 1 or > SlideTransition.MaximumAdvanceMilliseconds ||
            AnimationClicks.IsDefault || AnimationClicks.Length > SlideAnimations.MaximumEffects ||
            animations.IsDefault || animations.Length > SlideAnimations.MaximumEffects ||
            animations.Any(item => item is null || !SlideAnimations.IsValid(item)))
            throw new InvalidDataException("排练计时或动画提示超出支持范围。");

        var sequences = SlideAnimations.Sequences(animations).ToArray();
        var main = sequences.FirstOrDefault(sequence => sequence.TriggerObjectId is null);
        if (AnimationClicks.Length != main.ClickCount)
            throw new InvalidDataException("请完成本页的全部动画后再保留排练计时。");

        long latest = 0, basis = 0;
        int group = 0;
        foreach (var step in main.Steps.AsSpan())
        {
            if (step.ClickGroup != group)
            {
                group = step.ClickGroup;
                basis = AnimationClicks[group - 1];
                if (basis < latest)
                    throw new InvalidDataException("动画提示早于上一组效果的结束时间。");
            }
            latest = Math.Max(latest, basis + step.End);
        }
        if (!ObjectClicks.IsDefaultOrEmpty)
        {
            var triggers = new SlideObjectAnimationSchedule(sequences);
            foreach (var cue in triggers.Read(ObjectClicks)) latest = Math.Max(latest, cue.End);
        }
        if (latest > DurationMilliseconds)
            throw new InvalidDataException("请等待本页的动画播完再保留计时。");
        return (uint)(DurationMilliseconds - latest);
    }

    internal bool SameTiming(SlideRehearsal? other) => other is not null &&
        DurationMilliseconds == other.DurationMilliseconds && AnimationClicks.AsSpan().SequenceEqual(other.AnimationClicks.AsSpan()) &&
        ObjectClicks.AsSpan().SequenceEqual(other.ObjectClicks.AsSpan());

    internal static ImmutableArray<Slide> Reconcile(ImmutableArray<Slide> current, ImmutableArray<Slide> previous)
    {
        if (current.IsDefaultOrEmpty || !current.Any(slide => slide?.Rehearsal is not null)) return current;
        var before = previous.ToDictionary(slide => slide.Id);
        ImmutableArray<Slide>.Builder? adjusted = null;
        for (int index = 0; index < current.Length; index++)
        {
            var slide = current[index];
            if (slide?.Rehearsal is not { } take || !before.TryGetValue(slide.Id, out var old) || !take.SameTiming(old.Rehearsal))
                continue;
            if (slide.Transition?.AdvanceAfterMilliseconds != old.Transition?.AdvanceAfterMilliseconds ||
                slide.Animations.IsDefault || !slide.Animations.SequenceEqual(old.Animations))
                (adjusted ??= current.ToBuilder())[index] = slide with { Rehearsal = null };
        }
        return adjusted?.MoveToImmutable() ?? current;
    }
}

/// <summary>An explicit replacement or removal of one slide's rehearsal take.</summary>
public sealed record SlideRehearsalUpdate(Guid SlideId, SlideRehearsal? Take);

/// <summary>Commit a set of recorded pages together while retaining every other slide and asset.</summary>
public sealed record SetSlideRehearsal(ImmutableArray<SlideRehearsalUpdate> Updates) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Updates.IsDefault ? [] : Updates.Select(item => item?.SlideId ?? Guid.Empty).ToImmutableArray();

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("当前文档不是演示文稿。");
        if (Updates.IsDefaultOrEmpty || Updates.Length > deck.Slides.Length ||
            Updates.Any(item => item is null || item.SlideId == Guid.Empty) || Targets.Distinct().Count() != Updates.Length)
            throw new InvalidDataException("排练计时须指定互不重复的幻灯片。");

        var positions = deck.Slides.Select((slide, index) => (slide.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var result = deck.Slides.ToBuilder();
        bool changed = false;
        foreach (var update in Updates)
        {
            if (!positions.TryGetValue(update.SlideId, out int index))
                throw new EditConflictException("待保留排练计时的幻灯片已删除。");
            var slide = result[index];
            uint? delay = update.Take?.AdvanceDelay(slide.Animations);
            if (update.Take is null ? slide.Rehearsal is null : update.Take.SameTiming(slide.Rehearsal))
                continue;
            var transition = slide.Transition ?? new SlideTransition();
            result[index] = slide with { Transition = transition with { AdvanceAfterMilliseconds = delay }, Rehearsal = update.Take };
            changed = true;
        }
        return changed ? deck with { Slides = result.MoveToImmutable() } : deck;
    }
}
