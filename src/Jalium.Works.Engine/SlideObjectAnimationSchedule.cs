using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>A click on a slide object at an elapsed time after the slide's entrance transition.</summary>
public readonly record struct SlideAnimationObjectClick(Guid ObjectId, long ElapsedMilliseconds);

internal readonly record struct SlideObjectAnimationCue(SlideAnimationObjectClick Click, int Group, long End);

internal sealed class SlideObjectAnimationSchedule(IEnumerable<SlideAnimationSequence> sequences)
{
    private readonly Dictionary<Guid, long[]> _groups = sequences.Where(sequence => sequence.TriggerObjectId.HasValue)
        .ToDictionary(sequence => sequence.TriggerObjectId!.Value, sequence => sequence.GroupEnds());

    internal bool HasTrigger(Guid id) => _groups.ContainsKey(id);

    internal bool TryAccept(SlideAnimationObjectClick click, Dictionary<Guid, SlideObjectAnimationCue> last,
        out SlideObjectAnimationCue cue)
    {
        cue = default;
        if (!_groups.TryGetValue(click.ObjectId, out var ends)) return false;
        var previous = last.GetValueOrDefault(click.ObjectId);
        int group = previous.Group % (ends.Length - 1) + 1;
        if (click.ElapsedMilliseconds < previous.End || click.ElapsedMilliseconds > long.MaxValue - ends[group]) return false;
        cue = new(click, group, click.ElapsedMilliseconds + ends[group]);
        last[click.ObjectId] = cue;
        return true;
    }

    internal ImmutableArray<SlideObjectAnimationCue> Read(ImmutableArray<SlideAnimationObjectClick> clicks)
    {
        if (clicks.IsDefaultOrEmpty) return [];
        if (clicks.Length > SlideAnimations.MaximumObjectClicks)
            throw new InvalidDataException("对象动画点击记录超出支持数量。");
        var last = new Dictionary<Guid, SlideObjectAnimationCue>();
        var cues = ImmutableArray.CreateBuilder<SlideObjectAnimationCue>(clicks.Length);
        long previousTime = 0;
        foreach (var click in clicks)
        {
            if (click.ElapsedMilliseconds < previousTime || !TryAccept(click, last, out var cue))
                throw new InvalidDataException("对象动画点击须按时间排序，并在该对象的上一组动画结束后发生。");
            cues.Add(cue);
            previousTime = click.ElapsedMilliseconds;
        }
        return cues.MoveToImmutable();
    }
}
