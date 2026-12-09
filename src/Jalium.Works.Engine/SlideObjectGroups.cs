using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>A native PowerPoint group. Child frames use the coordinate space declared by <see cref="ChildBounds"/>.</summary>
public sealed record SlideObjectGroup(string Name, LogicalBounds ChildBounds, ImmutableArray<SlideObject> Children);

/// <summary>Combines objects at the selected layer without changing their identities or child-local coordinates.</summary>
public sealed record GroupSlideObjects(Guid SlideId, Guid GroupId, ImmutableArray<Guid> ObjectIds, string Name) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => ObjectIds.IsDefault ? [SlideId, GroupId] : [SlideId, GroupId, .. ObjectIds];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var (deck, slide) = SlideObjectTree.RequireSlide(document, SlideId);
        if (GroupId == Guid.Empty || !SlideObjectTree.ValidName(Name) || ObjectIds.IsDefaultOrEmpty || ObjectIds.Length < 2 ||
            ObjectIds.Length > slide.Objects.Length)
            throw new InvalidDataException("请为组合指定名称，并选择至少两个幻灯片对象。");
        var ids = ObjectIds.ToHashSet();
        var members = slide.Objects.Where(item => ids.Contains(item.Id)).ToImmutableArray();
        if (members.Length != ObjectIds.Length || ids.Count != ObjectIds.Length)
            throw new EditConflictException("选区包含重复或缺失的对象。");
        if (members.Any(item => item.Design?.PlaceholderIndex is not null))
            throw new InvalidOperationException("请先将占位符转换为独立对象，再进行组合。");

        var bounds = SlideObjectTree.Frame(members);
        var item = new SlideObject(GroupId, SlideObjectKind.Group, bounds) { Group = new(Name, bounds, members) };
        int above = slide.Objects.IndexOf(members[^1]);
        var objects = slide.Objects.Insert(above + 1, item).RemoveAll(member => ids.Contains(member.Id));
        return new SetSlides(deck.Slides.Replace(slide, slide with { Objects = objects })).Apply(deck);
    }
}

/// <summary>Releases a group into its current layer, preserving the members' projected geometry.</summary>
public sealed record UngroupSlideObject(Guid SlideId, Guid GroupId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SlideId, GroupId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var (deck, slide) = SlideObjectTree.RequireSlide(document, SlideId);
        int index = DocumentValidation.IndexOf(slide.Objects, item => item.Id == GroupId && item.Group is not null);
        var group = slide.Objects[index];
        var members = group.Group!.Children.Select(child =>
        {
            var member = SlideObjectTree.Place(group, child);
            if (group.Hidden && !member.Hidden) member = member with { Hidden = true };
            if (member.Table is not { } table || (table.Width == member.Bounds.Width && table.Height == member.Bounds.Height))
                return member;
            double width = member.Bounds.Width / table.Width, height = member.Bounds.Height / table.Height;
            return member with { Table = table with
            {
                ColumnWidths = table.ColumnWidths.Select(value => value * width).ToImmutableArray(),
                Rows = table.Rows.Select(row => row with { Height = row.Height * height }).ToImmutableArray()
            } };
        }).ToImmutableArray();
        var objects = slide.Objects.RemoveAt(index).InsertRange(index, members);
        return new SetSlides(deck.Slides.Replace(slide, slide with { Objects = objects })).Apply(deck);
    }
}

internal static class SlideObjectTree
{
    internal const int MaximumDepth = 10;
    internal const int MaximumObjects = 5_000;

    internal static (PresentationDocument Deck, Slide Slide) RequireSlide(OfficeDocument document, Guid id)
    {
        if (document is not PresentationDocument deck) throw new InvalidOperationException("仅演示文稿支持幻灯片组合。");
        var slide = deck.Slides.FirstOrDefault(slide => slide.Id == id) ?? throw new EditConflictException("幻灯片已不存在。");
        return (deck, slide);
    }

    internal static bool ValidName(string? name)
    {
        if (name is not { Length: > 0 and <= 255 } || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) return false;
        try { XmlConvert.VerifyXmlChars(name); return true; }
        catch (XmlException) { return false; }
    }

    internal static bool ValidFrame(LogicalBounds? frame) => frame is { Width: >= 0 and <= 14_400, Height: >= 0 and <= 14_400 } &&
        double.IsFinite(frame.X) && double.IsFinite(frame.Y);

    internal static Guid? RootOf(ImmutableArray<SlideObject> objects, Guid member) => objects
        .FirstOrDefault(item => item.Id == member ||
            item.Group is { } group && All(group.Children).Any(child => child.Id == member))?.Id;

    internal static IEnumerable<SlideObject> All(ImmutableArray<SlideObject> objects, int depth = 0)
    {
        if (objects.IsDefault || depth > MaximumDepth) throw new InvalidDataException("组合嵌套或对象数据超出支持范围。");
        foreach (var item in objects)
        {
            if (item is null) throw new InvalidDataException("幻灯片对象为空。");
            yield return item;
            if (item.Group is not { } group) continue;
            foreach (var member in All(group.Children, depth + 1))
                yield return member;
        }
    }

    internal static ImmutableArray<SlideObject> Map(ImmutableArray<SlideObject> objects, Func<SlideObject, SlideObject> update, int depth = 0)
    {
        if (objects.IsDefault || depth > MaximumDepth) throw new InvalidDataException("组合嵌套或对象数据超出支持范围。");
        ImmutableArray<SlideObject>.Builder? changed = null;
        for (int index = 0; index < objects.Length; index++)
        {
            var original = objects[index] ?? throw new InvalidDataException("幻灯片对象为空。");
            var item = update(original);
            if (item.Group is { } group)
            {
                var children = Map(group.Children, update, depth + 1);
                if (children != group.Children) item = item with { Group = group with { Children = children } };
            }
            if (!ReferenceEquals(item, original)) (changed ??= objects.ToBuilder())[index] = item;
        }
        return changed?.MoveToImmutable() ?? objects;
    }

    internal static LogicalBounds Frame(ImmutableArray<SlideObject> items) => new(
        items.Min(item => item.Bounds.X), items.Min(item => item.Bounds.Y),
        items.Max(item => item.Bounds.X + item.Bounds.Width) - items.Min(item => item.Bounds.X),
        items.Max(item => item.Bounds.Y + item.Bounds.Height) - items.Min(item => item.Bounds.Y));

    internal static IEnumerable<SlideObject> Project(ImmutableArray<SlideObject> objects, bool includeGroups = false, bool includeHidden = true)
    {
        foreach (var item in objects)
            foreach (var leaf in Project(item, includeGroups, includeHidden))
                yield return leaf;
    }

    internal static IEnumerable<SlideObject> Project(SlideObject item, bool includeGroups = false, bool includeHidden = true)
    {
        if (!includeHidden && item.Hidden) yield break;
        if (item.Group is not { } group) { yield return item; yield break; }
        if (includeGroups) yield return item;
        foreach (var member in group.Children)
            foreach (var leaf in Project(Place(item, member), includeGroups, includeHidden))
                yield return leaf;
    }

    internal static SlideObject Place(SlideObject parent, SlideObject child) =>
        Place(child, parent.Group!.ChildBounds, parent.Bounds, parent.Rotation, parent.FlipHorizontal, parent.FlipVertical);

    internal static SlideObject Place(SlideObject child, LogicalBounds space, LogicalBounds frame, double rotation,
        bool flipHorizontal = false, bool flipVertical = false)
    {
        if (space == frame && rotation % 360 == 0 && !flipHorizontal && !flipVertical) return child;
        var local = child.Bounds;
        double scaleX = space.Width == 0 ? 1 : frame.Width / space.Width;
        double scaleY = space.Height == 0 ? 1 : frame.Height / space.Height;
        double dx = (local.X + local.Width / 2 - (space.X + space.Width / 2)) * (flipHorizontal ? -scaleX : scaleX);
        double dy = (local.Y + local.Height / 2 - (space.Y + space.Height / 2)) * (flipVertical ? -scaleY : scaleY);
        (dx, dy) = Rotate(dx, dy, rotation);

        // Office scales the child frame in the closest quarter-turn orientation.
        bool swapAxes = SwapsScaleAxes(child.Rotation);
        double width = local.Width * (swapAxes ? scaleY : scaleX), height = local.Height * (swapAxes ? scaleX : scaleY);
        var bounds = new LogicalBounds(frame.X + frame.Width / 2 + dx - width / 2, frame.Y + frame.Height / 2 + dy - height / 2, width, height);
        return child with
        {
            Bounds = bounds,
            Rotation = NormalizeAngle(rotation + (flipHorizontal != flipVertical ? -child.Rotation : child.Rotation)),
            FlipHorizontal = flipHorizontal ^ child.FlipHorizontal,
            FlipVertical = flipVertical ^ child.FlipVertical
        };
    }

    internal static bool ReflectArtwork(SlideObject item) =>
        (item.Kind is SlideObjectKind.Image or SlideObjectKind.Line || item.Kind == SlideObjectKind.Media && item.AssetId is not null) &&
        (item.FlipHorizontal || item.FlipVertical);

    internal static (double X, double Y) Rotate(double x, double y, double angle)
    {
        if (angle % 360 == 0) return (x, y);
        var (sin, cos) = Math.SinCos(angle % 360 * Math.PI / 180);
        return (x * cos - y * sin, x * sin + y * cos);
    }

    internal static bool SwapsScaleAxes(double rotation) => NormalizeAngle(rotation) is >= 45 and < 135 or >= 225 and < 315;

    internal static double NormalizeAngle(double angle) => (angle % 360 + 360) % 360;
}
