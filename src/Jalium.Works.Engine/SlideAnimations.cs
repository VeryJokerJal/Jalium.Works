using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideAnimationKind { Appear, FadeIn, Disappear, FadeOut, FlyIn, FlyOut, Spin, GrowShrink, MotionPath }
public enum SlideAnimationTrigger { OnClick, WithPrevious, AfterPrevious }
public enum SlideAnimationDirection { Bottom, Top, Right, Left, BottomRight, BottomLeft, TopRight, TopLeft }
public enum SlideAnimationPartKind { Paragraph, ShapeBackground, ChartSeries, ChartBackground }

/// <summary>An independently animated part of a slide object. Paragraphs and series use zero-based indices.</summary>
public readonly record struct SlideAnimationPart(SlideAnimationPartKind Kind, int Index = 0);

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

/// <summary>One effect in a slide sequence. Durations and delays are in milliseconds.</summary>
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideAnimationPart? Part { get; init; }
    /// <summary>The slide object whose click advances this sequence. Null uses the slide's main sequence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TriggerObjectId { get; init; }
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
    internal const int MaximumEffects = 512, MaximumObjectClicks = 4096;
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

    internal static bool IsValid(SlideAnimation animation) => animation.Id != Guid.Empty && animation.ObjectId != Guid.Empty && animation.TriggerObjectId != Guid.Empty &&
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
        var shapes = new Dictionary<Guid, SlideObject>();
        foreach (var shape in SlideObjectTree.All(objects)) shapes.TryAdd(shape.Id, shape);
        var ids = new HashSet<Guid>();
        int segments = 0;
        foreach (var effect in effects)
        {
            if (effect is null || !IsValid(effect) || !shapes.TryGetValue(effect.ObjectId, out var shape) ||
                !SupportsPart(shape, effect.Part) || !ids.Add(effect.Id))
                throw new InvalidDataException("动画效果、目标部件或时间设置无效。");
            if (effect.TriggerObjectId is { } trigger && !shapes.ContainsKey(trigger))
                throw new InvalidDataException("动画触发对象必须在同一张幻灯片上。");
            segments += effect.Path?.Segments.Length ?? 0;
            if (segments > MaximumPathSegmentsPerSlide)
                throw new InvalidDataException("幻灯片的运动路径节点超出支持数量。");
        }
        if (Sequences(effects).Any(sequence => sequence.Steps.Any(step => step.Start > int.MaxValue)))
            throw new InvalidDataException("动画组超出 PPTX 支持的计时范围。");
    }

    internal static bool HasTextParts(SlideObject shape) =>
        shape.Kind is SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse;

    internal static bool SupportsPart(SlideObject shape, SlideAnimationPart? part) => part is not { } target || target.Kind switch
    {
        SlideAnimationPartKind.Paragraph => HasTextParts(shape) && target.Index >= 0 &&
            target.Index < (shape.RichText is { Paragraphs.IsDefault: false } rich ? rich.Paragraphs.Length : CountPlainParagraphs(shape.Text)),
        SlideAnimationPartKind.ShapeBackground => target.Index == 0 && HasTextParts(shape),
        SlideAnimationPartKind.ChartSeries => shape.Kind == SlideObjectKind.Chart && shape.Chart is { Series.IsDefault: false } chart &&
            (uint)target.Index < (uint)chart.Series.Length,
        SlideAnimationPartKind.ChartBackground => target.Index == 0 && shape is { Kind: SlideObjectKind.Chart, Chart: not null },
        _ => false
    };

    private static int CountPlainParagraphs(string? text) => text is null ? 0 : text.ReplaceLineEndings("\n").Count(character => character == '\n') + 1;

    internal static ImmutableArray<SlideAnimationPart> BuildParts(SlideObject shape, SlideAnimationPartKind kind, bool includeBackground)
    {
        var parts = ImmutableArray.CreateBuilder<SlideAnimationPart>();
        switch (kind)
        {
            case SlideAnimationPartKind.Paragraph when HasTextParts(shape):
                if (includeBackground) parts.Add(new(SlideAnimationPartKind.ShapeBackground));
                var text = shape.EditableRichText();
                for (int index = 0; index < text.Paragraphs.Length; index++)
                {
                    var paragraph = text.Paragraphs[index];
                    if (paragraph.Runs.Any(run => run.Equation is not null || !string.IsNullOrWhiteSpace(run.Text)))
                        parts.Add(new(kind, index));
                }
                break;
            case SlideAnimationPartKind.ChartSeries when shape.Chart is { } chart:
                if (includeBackground) parts.Add(new(SlideAnimationPartKind.ChartBackground));
                for (int index = 0; index < chart.Series.Length; index++) parts.Add(new(kind, index));
                break;
        }
        return parts.ToImmutable();
    }

    internal static IEnumerable<SlideAnimationSequence> Sequences(ImmutableArray<SlideAnimation> effects) =>
        effects.GroupBy(effect => effect.TriggerObjectId).OrderBy(lane => lane.Key.HasValue)
            .Select(lane => new SlideAnimationSequence(lane.Key, Schedule([.. lane], lane.Key.HasValue)));

    internal static ImmutableArray<SlideAnimationStep> Schedule(ImmutableArray<SlideAnimation> effects, bool objectTriggered = false)
    {
        int group = objectTriggered ? 1 : 0;
        long previousStart = 0, previousEnd = 0;
        var result = ImmutableArray.CreateBuilder<SlideAnimationStep>(effects.Length);
        foreach (var effect in effects)
        {
            if (effect.Trigger == SlideAnimationTrigger.OnClick && (!objectTriggered || result.Count != 0))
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

internal readonly record struct SlideAnimationSequence(Guid? TriggerObjectId, ImmutableArray<SlideAnimationStep> Steps)
{
    internal int ClickCount => Steps.IsDefaultOrEmpty ? 0 : Steps[^1].ClickGroup;

    internal long[] GroupEnds()
    {
        var ends = new long[ClickCount + 1];
        foreach (var step in Steps.AsSpan()) ends[step.ClickGroup] = Math.Max(ends[step.ClickGroup], step.End);
        return ends;
    }
}
