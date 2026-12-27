using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    private Dictionary<int, List<SlideObject>> PlanLinks(Layout layout, Func<SlideObject, bool> overflows)
    {
        var plans = new Dictionary<int, List<SlideObject>>();
        var visible = new Dictionary<int, SourcePage>();
        foreach (var page in layout.Pages)
            foreach (int id in page.Objects)
                if (layout.Objects.TryGetValue(id, out var entry) && entry.Parent == page.Id &&
                    _shapes.TryGetValue(id, out var art) && !art.Hidden && art.Box is not null)
                    visible.Add(id, page);

        foreach (var group in visible.Keys.Select(id => layout.Objects[id]).Where(entry => entry.Story.HasValue)
                     .GroupBy(entry => entry.Story!.Value))
        {
            token.ThrowIfCancellationRequested();
            if (group.Count() < 2 || !_stories.TryGetValue(group.Key, out var text) || string.IsNullOrWhiteSpace(text))
                continue;
            var frames = InFlowOrder(group);
            if (frames is null) continue;
            var areas = frames.Select(id => TextAreas(visible[id], id, _shapes[id].Box!)).ToArray();
            if (text.EndsWith('\n')) text = text[..^1];
            for (int size = 11; size >= 7; size--)
            {
                int cursor = 0;
                var story = new Dictionary<int, List<SlideObject>>();
                for (int i = 0; i < frames.Count; i++)
                {
                    int id = frames[i];
                    var shape = _shapes[id];
                    List<SlideObject> items = cursor == text.Length ? [] :
                        FitText($"对象 {id}", text[cursor..], shape, shape.Box!, areas[i], overflows, size) ?? [];
                    story.Add(id, items);
                    cursor += items.Sum(item => item.Text.Length);
                }
                if (cursor != text.Length) continue;
                foreach (var item in story) plans.Add(item.Key, item.Value);
                break;
            }
        }
        return plans;
    }

    // An id shared by several shapes is insufficient evidence of a link. Require a single reciprocal chain.
    private static List<int>? InFlowOrder(IEnumerable<SourceObject> group)
    {
        var remaining = group.ToDictionary(item => item.Id);
        if (remaining.Count > 64) return null;
        var first = remaining.Values.Where(item => item.Previous is null).ToArray();
        if (first.Length != 1) return null;
        var order = new List<int>();
        int? cursor = first[0].Id, previous = null;
        while (cursor is int id)
        {
            if (!remaining.Remove(id, out var frame) || frame.Previous != previous) return null;
            order.Add(id);
            previous = id;
            cursor = frame.Next;
        }
        return remaining.Count == 0 ? order : null;
    }
}
