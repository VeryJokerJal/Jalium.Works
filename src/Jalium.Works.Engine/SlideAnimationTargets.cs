using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class SlideAnimationTargets
{
    internal static ImmutableArray<Slide> Reconcile(ImmutableArray<Slide> current, ImmutableArray<Slide> previous)
    {
        if (current.IsDefaultOrEmpty || !current.Any(slide => slide is { Animations.IsDefaultOrEmpty: false })) return current;
        var old = previous.ToDictionary(slide => slide.Id);
        ImmutableArray<Slide>.Builder? revised = null;
        for (int index = 0; index < current.Length; index++)
        {
            var slide = current[index];
            if (slide is null || slide.Objects.IsDefault || slide.Animations.IsDefaultOrEmpty ||
                !old.TryGetValue(slide.Id, out var prior) || prior.Objects == slide.Objects || prior.Animations.IsDefaultOrEmpty)
                continue;
            var effects = ReconcileSlide(slide, prior);
            if (effects != slide.Animations) (revised ??= current.ToBuilder())[index] = slide with { Animations = effects };
        }
        return revised?.MoveToImmutable() ?? current;
    }

    private static ImmutableArray<SlideAnimation> ReconcileSlide(Slide slide, Slide prior)
    {
        var remaining = new Dictionary<Guid, SlideObject>();
        foreach (var item in SlideObjectTree.All(slide.Objects)) remaining.TryAdd(item.Id, item);
        var original = SlideObjectTree.All(prior.Objects).ToDictionary(item => item.Id);
        var previousEffects = prior.Animations.ToDictionary(effect => effect.Id);
        var paragraphMaps = new Dictionary<Guid, int[]>();
        var seriesMaps = new Dictionary<Guid, int[]>();
        var revised = ImmutableArray.CreateBuilder<SlideAnimation>(slide.Animations.Length);
        bool changed = false;
        var lostClicks = new HashSet<Guid?>();
        foreach (var effect in slide.Animations)
        {
            if (effect is null || !previousEffects.TryGetValue(effect.Id, out var previous) || previous != effect)
            {
                // Explicit edits are validated by the caller.
                if (effect is not null) lostClicks.Remove(effect.TriggerObjectId);
                revised.Add(effect!);
                continue;
            }
            if (effect.TriggerObjectId is { } trigger && !remaining.ContainsKey(trigger) ||
                !remaining.TryGetValue(effect.ObjectId, out var target))
            {
                Remove(effect);
                continue;
            }
            if (effect.Part is not { } part)
            {
                Keep(effect);
                continue;
            }
            var before = original[effect.ObjectId];
            if (part.Kind == SlideAnimationPartKind.Paragraph && SlideAnimations.HasTextParts(target) &&
                (target.RichText != before.RichText || target.Text != before.Text))
            {
                if (!paragraphMaps.TryGetValue(effect.ObjectId, out var map))
                {
                    map = Match(before.EditableRichText().Paragraphs, target.EditableRichText().Paragraphs, paragraph => paragraph.PlainText);
                    paragraphMaps.Add(effect.ObjectId, map);
                }
                part = part with { Index = map[part.Index] };
            }
            else if (part.Kind == SlideAnimationPartKind.ChartSeries && before.Chart is { } oldChart && target.Chart is { } chart &&
                chart.Series != oldChart.Series)
            {
                if (!seriesMaps.TryGetValue(effect.ObjectId, out var map))
                {
                    map = Match(oldChart.Series, chart.Series, series => series.Name);
                    seriesMaps.Add(effect.ObjectId, map);
                }
                part = part with { Index = map[part.Index] };
            }
            if (!SlideAnimations.SupportsPart(target, part))
            {
                Remove(effect);
                continue;
            }
            changed |= part != effect.Part;
            Keep(part == effect.Part ? effect : effect with { Part = part });
        }
        return changed ? revised.ToImmutable() : slide.Animations;

        void Remove(SlideAnimation effect)
        {
            changed = true;
            if (effect.Trigger == SlideAnimationTrigger.OnClick) lostClicks.Add(effect.TriggerObjectId);
        }

        void Keep(SlideAnimation effect)
        {
            if (lostClicks.Remove(effect.TriggerObjectId) && effect.Trigger != SlideAnimationTrigger.OnClick)
                effect = effect with { Trigger = SlideAnimationTrigger.OnClick };
            revised.Add(effect);
        }
    }

    private static int[] Match<T>(ImmutableArray<T> previous, ImmutableArray<T> current, Func<T, string> content) where T : class
    {
        int[] mapped = new int[previous.Length];
        Array.Fill(mapped, -1);
        bool[] used = new bool[current.Length];
        // A paragraph or series may keep its identity while changing its position.
        MatchKeys<T>(item => item, ReferenceEqualityComparer.Instance);
        MatchKeys(content, StringComparer.Ordinal);
        if (previous.Length == current.Length)
        {
            // In-place editing creates a new record. Retain its slot after matching retained content.
            for (int index = 0; index < mapped.Length; index++)
                if (mapped[index] < 0 && !used[index]) mapped[index] = index;
        }
        return mapped;

        void MatchKeys<TKey>(Func<T, TKey> key, IEqualityComparer<TKey> comparer) where TKey : notnull
        {
            var positions = new Dictionary<TKey, Queue<int>>(comparer);
            for (int index = 0; index < current.Length; index++)
            {
                if (used[index]) continue;
                var value = key(current[index]);
                if (!positions.TryGetValue(value, out var matches)) positions.Add(value, matches = new());
                matches.Enqueue(index);
            }
            for (int index = 0; index < previous.Length; index++)
            {
                if (mapped[index] >= 0 || !positions.TryGetValue(key(previous[index]), out var matches) ||
                    !matches.TryDequeue(out int replacement)) continue;
                mapped[index] = replacement;
                used[replacement] = true;
            }
        }
    }
}
