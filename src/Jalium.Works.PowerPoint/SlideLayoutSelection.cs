using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

/// <summary>Resolves a set of independent object frames in slide coordinates and applies changes in their native layers.</summary>
internal sealed class SlideLayoutSelection
{
    internal Slide Slide { get; }
    internal Item[] Items { get; }
    private readonly IReadOnlySet<Guid> _selected;

    internal SlideLayoutSelection(Slide slide, IReadOnlySet<Guid> selected)
    {
        Slide = slide;
        _selected = selected;
        var items = new List<Item>(selected.Count);
        int selectedDepth = int.MaxValue;
        foreach (var location in SlideObjectTree.Locations(slide.Objects))
        {
            if (location.Depth > selectedDepth) continue;
            selectedDepth = int.MaxValue;
            if (!selected.Contains(location.Source.Id)) continue;
            if (!location.CanTransform)
                throw new ArgumentException("所在组合的尺寸无法定位其成员。", nameof(selected));
            items.Add(new(location, DocumentOutput.FitSlideTextFrame(location.Projected)));
            selectedDepth = location.Depth;
        }
        if (items.Count == 0 || items.Count != selected.Count)
            throw new ArgumentException("请选择本页对象，每个组合和它的成员只能选其中一层。", nameof(selected));
        Items = [.. items];
    }

    internal IEnumerable<SlideObject> SnapCandidates() => Walk(Slide.Objects, null);

    private IEnumerable<SlideObject> Walk(IEnumerable<SlideObject> layer, SlideObject? parent)
    {
        foreach (var item in layer)
        {
            if (item.Hidden || _selected.Contains(item.Id)) continue;
            var projected = parent is null ? item : SlideObjectTree.Place(parent, item);
            if (item.Group is { } group && SlideObjectTree.All(group.Children).Any(child => _selected.Contains(child.Id)))
            {
                foreach (var sibling in Walk(group.Children, projected)) yield return sibling;
            }
            else yield return DocumentOutput.FitSlideTextFrame(projected);
        }
    }

    internal Slide Apply(Func<SlideObject, SlideObject> transform) => TryApply(transform) ??
        throw new InvalidDataException("变换后的尺寸超出对象所在图层的可编辑范围。");

    internal Slide? TryApply(Func<SlideObject, SlideObject> transform)
    {
        var updates = new Dictionary<Guid, SlideObject>(Items.Length);
        foreach (var item in Items)
        {
            var changed = transform(item.Projected);
            if (changed == item.Projected) continue;
            if (!double.IsFinite(changed.Bounds.X) || !double.IsFinite(changed.Bounds.Y) ||
                !double.IsFinite(changed.Bounds.Width) || changed.Bounds.Width < 0 ||
                !double.IsFinite(changed.Bounds.Height) || changed.Bounds.Height < 0) return null;
            changed = DocumentOutput.FitSlideTextFrame(changed);
            var local = item.Location.ToLocal(changed);
            if (local is null || !SlideObjectTree.ValidFrame(local.Bounds) || !double.IsFinite(local.Rotation) ||
                local.Group is null && local.Connector is null && (local.Bounds.Width == 0 || local.Bounds.Height == 0))
                return null;
            if (local != item.Location.Source) updates.Add(local.Id, local);
        }
        return updates.Count == 0 ? Slide : Slide with
        {
            Objects = SlideObjectTree.Map(Slide.Objects, item => updates.GetValueOrDefault(item.Id, item))
        };
    }

    internal readonly record struct Item(SlideObjectLocation Location, SlideObject Projected);
}
