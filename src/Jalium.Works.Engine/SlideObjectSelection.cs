using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Renames, shows, hides or reorders an object within its own layer of the slide's object tree.</summary>
public sealed record SetSlideObjectProperties(Guid SlideId, Guid ObjectId, string? Name = null, bool? Hidden = null,
    int? LayerIndex = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SlideId, ObjectId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var (deck, slide) = SlideObjectTree.RequireSlide(document, SlideId);
        if (Name is not null && !SlideObjectTree.ValidName(Name))
            throw new InvalidDataException("请输入 1 至 255 个字符的有效对象名称。");

        var objects = EditLayer(slide.Objects, out bool found);
        if (!found) throw new EditConflictException("要编辑的幻灯片对象已不存在。");
        return objects == slide.Objects ? deck : new SetSlides(deck.Slides.Replace(slide, slide with { Objects = objects })).Apply(deck);

        ImmutableArray<SlideObject> EditLayer(ImmutableArray<SlideObject> layer, out bool present)
        {
            for (int index = 0; index < layer.Length; index++)
            {
                var shape = layer[index];
                if (shape.Id == ObjectId)
                {
                    present = true;
                    int destination = LayerIndex ?? index;
                    if ((uint)destination >= (uint)layer.Length)
                        throw new InvalidDataException("层级位置需要在同一幻灯片或组合内。");
                    var next = Name is null ? shape : SlideObjectSelection.Rename(shape, Name);
                    if (Hidden is { } hidden && hidden != next.Hidden) next = next with { Hidden = hidden };
                    if (destination != index) return layer.RemoveAt(index).Insert(destination, next);
                    return next == shape ? layer : layer.SetItem(index, next);
                }
                if (shape.Group is not { } group) continue;
                var children = EditLayer(group.Children, out bool inGroup);
                if (!inGroup) continue;
                present = true;
                return children == group.Children ? layer : layer.SetItem(index, shape with { Group = group with { Children = children } });
            }
            present = false;
            return layer;
        }
    }
}

internal readonly record struct SlideObjectLayer(SlideObject Object, Guid? ParentId, int Depth, int Index, int SiblingCount,
    bool HiddenByAncestor);

internal static class SlideObjectSelection
{
    internal static IEnumerable<SlideObjectLayer> Layers(ImmutableArray<SlideObject> objects, Guid? parent = null,
        int depth = 0, bool hiddenByAncestor = false)
    {
        for (int index = objects.Length - 1; index >= 0; index--)
        {
            var item = objects[index];
            yield return new(item, parent, depth, index, objects.Length, hiddenByAncestor);
            if (item.Group is { } group)
                foreach (var child in Layers(group.Children, item.Id, depth + 1, hiddenByAncestor || item.Hidden))
                    yield return child;
        }
    }

    internal static string? ExplicitName(SlideObject item) => item.Group?.Name ?? item.Name;

    internal static string? NativeName(SlideObject item) =>
        item.MorphKey is { } key ? "!!" + key : ExplicitName(item);

    internal static string Label(SlideObject item)
    {
        if (NativeName(item) is { } name) return name;
        string label = SlideReadingOrder.GetName(item).ReplaceLineEndings(" ");
        return label.Length <= 160 ? label : label[..(char.IsHighSurrogate(label[158]) ? 158 : 159)] + "…";
    }

    internal static string? MorphKey(string? name) => name is { Length: > 2 } && name.StartsWith("!!", StringComparison.Ordinal) &&
        SlideMorphKeys.IsValid(name[2..]) ? name[2..] : null;

    internal static SlideObject Rename(SlideObject item, string name)
    {
        string? key = MorphKey(name);
        if (key is not null) return item.MorphKey == key ? item : item with { MorphKey = key };
        return item.Group is { } group
            ? item with { Group = group with { Name = name }, MorphKey = null }
            : item with { Name = name, MorphKey = null };
    }
}
