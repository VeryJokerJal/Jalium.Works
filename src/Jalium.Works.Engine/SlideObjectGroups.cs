using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>A native PowerPoint group. Child frames use the coordinate space declared by <see cref="ChildBounds"/>.</summary>
public sealed record SlideObjectGroup(string Name, LogicalBounds ChildBounds, ImmutableArray<SlideObject> Children)
{
    /// <summary>Optional semantic hierarchy. Node text is stored once on the corresponding child shape.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideDiagramStructure? Diagram { get; init; }
}

/// <summary>Combines objects at the selected layer without changing their identities or child-local coordinates.</summary>
public sealed record GroupSlideObjects(Guid SlideId, Guid GroupId, ImmutableArray<Guid> ObjectIds, string Name) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => ObjectIds.IsDefault ? [SlideId, GroupId] : [SlideId, GroupId, .. ObjectIds];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var (deck, slide) = SlideObjectTree.RequireSlide(document, SlideId);
        if (GroupId == Guid.Empty || !SlideObjectTree.ValidName(Name) || ObjectIds.IsDefaultOrEmpty || ObjectIds.Length < 2 ||
            ObjectIds.Length > SlideObjectTree.MaximumObjects)
            throw new InvalidDataException("请为组合指定名称，并选择至少两个幻灯片对象。");
        if (SlideObjectTree.Find(slide.Objects, GroupId) is not null)
            throw new EditConflictException("此组合标识已经存在。");
        var location = SlideObjectTree.Find(slide.Objects, ObjectIds[0])
            ?? throw new EditConflictException("选区包含已删除的对象。");
        var ids = ObjectIds.ToHashSet();
        var members = location.Layer.Where(item => ids.Contains(item.Id)).ToImmutableArray();
        if (members.Length != ObjectIds.Length || ids.Count != ObjectIds.Length)
            throw new EditConflictException("请选择同一层中的不同对象。");
        if (members.Any(item => item.Design?.PlaceholderIndex is not null))
            throw new InvalidOperationException("请先将占位符转换为独立对象，再进行组合。");

        var bounds = SlideObjectTree.Frame(members);
        var item = new SlideObject(GroupId, SlideObjectKind.Group, bounds) { Group = new(Name, bounds, members) };
        int above = location.Layer.IndexOf(members[^1]);
        var layer = location.Layer.Insert(above + 1, item).RemoveAll(member => ids.Contains(member.Id));
        var objects = SlideObjectTree.ReplaceLayer(slide.Objects, location, layer);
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
        var location = SlideObjectTree.Find(slide.Objects, GroupId);
        if (location is not { } found || found.Source.Group is not { } content)
            throw new EditConflictException("找不到要取消的组合。");
        var group = found.Projected;
        var members = content.Children.Select(child =>
        {
            var member = SlideObjectTree.Place(group, child);
            if (found.Parent is { } parent)
                member = SlideObjectTree.Unplace(parent, member)
                    ?? throw new InvalidDataException("此组合无法在所在图层保持对象的尺寸和位置。");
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
        var layer = found.Layer.RemoveAt(found.Index).InsertRange(found.Index, members);
        var objects = SlideObjectTree.ReplaceLayer(slide.Objects, found, layer);
        return new SetSlides(deck.Slides.Replace(slide, slide with { Objects = objects })).Apply(deck);
    }
}

internal readonly record struct SlideObjectLocation(ImmutableArray<SlideObject> Layer, int Index, SlideObject? Parent,
    int Depth, bool HiddenByAncestor)
{
    internal SlideObject Source => Layer[Index];
    internal SlideObject Projected => Parent is null ? Source : SlideObjectTree.Place(Parent, Source);
    internal bool IsVisible => !HiddenByAncestor && !Source.Hidden;
    internal bool CanTransform => Parent is null || SlideObjectTree.CanUnplace(Parent);

    internal SlideObject? ToLocal(SlideObject edited)
    {
        if (Parent is null) return edited;
        if (SlideObjectTree.Unplace(Parent, edited) is not { } local) return null;
        var source = Source;
        var original = Projected;
        var bounds = local.Bounds;
        bool sameAxes = SlideObjectTree.SwapsScaleAxes(source.Rotation) == SlideObjectTree.SwapsScaleAxes(local.Rotation);
        double width = sameAxes && edited.Bounds.Width == original.Bounds.Width ? source.Bounds.Width : bounds.Width;
        double height = sameAxes && edited.Bounds.Height == original.Bounds.Height ? source.Bounds.Height : bounds.Height;
        return local with
        {
            Bounds = new(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height),
            Rotation = edited.Rotation == original.Rotation ? source.Rotation : local.Rotation
        };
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

    internal static SlideObjectLocation? Find(ImmutableArray<SlideObject> objects, Guid id)
    {
        foreach (var location in Locations(objects))
            if (location.Source.Id == id) return location;
        return null;
    }

    internal static IEnumerable<SlideObjectLocation> Locations(ImmutableArray<SlideObject> objects, SlideObject? parent = null,
        int depth = 0, bool hiddenByAncestor = false)
    {
        for (int index = 0; index < objects.Length; index++)
        {
            var item = objects[index];
            var location = new SlideObjectLocation(objects, index, parent, depth, hiddenByAncestor);
            yield return location;
            if (item.Group is { } group)
                foreach (var child in Locations(group.Children, location.Projected, depth + 1, hiddenByAncestor || item.Hidden))
                    yield return child;
        }
    }

    internal static ImmutableArray<SlideObject> ReplaceLayer(ImmutableArray<SlideObject> objects, SlideObjectLocation location,
        ImmutableArray<SlideObject> layer) => location.Parent is { } parent
        ? Map(objects, item => item.Id == parent.Id ? item with { Group = item.Group! with { Children = layer } } : item)
        : layer;

    internal static ImmutableArray<SlideObject> Remove(ImmutableArray<SlideObject> objects, IReadOnlySet<Guid> ids)
    {
        var remaining = objects.ToBuilder();
        for (int index = objects.Length - 1; index >= 0; index--)
        {
            var item = objects[index];
            if (ids.Contains(item.Id)) remaining.RemoveAt(index);
            else if (item.Group is { } group)
            {
                var children = Remove(group.Children, ids);
                if (children.IsEmpty) remaining.RemoveAt(index);
                else if (children != group.Children) remaining[index] = item with { Group = group with { Children = children } };
            }
        }
        return remaining.Count == objects.Length && remaining.SequenceEqual(objects) ? objects : remaining.ToImmutable();
    }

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

    internal static SlideObject Place(SlideObject parent, SlideObject child)
    {
        var group = parent.Group!;
        var placed = Place(child, group.ChildBounds, parent.Bounds, parent.Rotation, parent.FlipHorizontal, parent.FlipVertical);
        if (child.Connector is not { } connector || connector.Start is null && connector.End is null) return placed;
        var (scaleX, scaleY) = Scale(group.ChildBounds, parent.Bounds);
        if (Math.Abs(scaleX - scaleY) <= 1e-8) return placed;

        // Non-uniform group scaling projects each rotated child in its own frame.
        // Align with the shape's painted site in that frame, including nested groups.
        return SlideConnectorGeometry.Reposition(placed, ProjectSite(connector.Start), ProjectSite(connector.End));

        SlideConnectorPoint? ProjectSite(SlideConnectorAnchor? anchor)
        {
            if (anchor is null || group.Children.FirstOrDefault(item => item.Id == anchor.ShapeId) is not { } target) return null;
            var display = Place(target, group.ChildBounds, parent.Bounds, parent.Rotation, parent.FlipHorizontal, parent.FlipVertical);
            return SlideConnectorGeometry.TryConnectionSite(display, anchor.Site, out var point) ? point : null;
        }
    }

    internal static SlideObject Place(SlideObject child, LogicalBounds space, LogicalBounds frame, double rotation,
        bool flipHorizontal = false, bool flipVertical = false)
    {
        if (space == frame && rotation % 360 == 0 && !flipHorizontal && !flipVertical) return child;
        var local = child.Bounds;
        var (scaleX, scaleY) = Scale(space, frame);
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

    internal static bool CanUnplace(SlideObject parent)
    {
        var (scaleX, scaleY) = Scale(parent.Group!.ChildBounds, parent.Bounds);
        return double.IsFinite(scaleX) && scaleX > 0 && double.IsFinite(scaleY) && scaleY > 0;
    }

    internal static SlideObject? Unplace(SlideObject parent, SlideObject child)
    {
        var space = parent.Group!.ChildBounds;
        var frame = parent.Bounds;
        var world = child.Bounds;
        if (space == frame && parent.Rotation % 360 == 0 && !parent.FlipHorizontal && !parent.FlipVertical) return child;
        if (!CanUnplace(parent)) return null;
        var (scaleX, scaleY) = Scale(space, frame);
        var (x, y) = Rotate(world.X + world.Width / 2 - (frame.X + frame.Width / 2),
            world.Y + world.Height / 2 - (frame.Y + frame.Height / 2), -parent.Rotation);
        double rotation = NormalizeAngle((child.Rotation - parent.Rotation) * (parent.FlipHorizontal != parent.FlipVertical ? -1 : 1));
        bool swapAxes = SwapsScaleAxes(rotation);
        double width = world.Width / (swapAxes ? scaleY : scaleX), height = world.Height / (swapAxes ? scaleX : scaleY);
        var bounds = new LogicalBounds(
            space.X + (space.Width - width) / 2 + x / (parent.FlipHorizontal ? -scaleX : scaleX),
            space.Y + (space.Height - height) / 2 + y / (parent.FlipVertical ? -scaleY : scaleY),
            width, height);
        return child with
        {
            Bounds = bounds, Rotation = rotation,
            FlipHorizontal = parent.FlipHorizontal ^ child.FlipHorizontal,
            FlipVertical = parent.FlipVertical ^ child.FlipVertical
        };
    }

    private static (double X, double Y) Scale(LogicalBounds space, LogicalBounds frame) =>
        (space.Width == 0 ? 1 : frame.Width / space.Width, space.Height == 0 ? 1 : frame.Height / space.Height);

    internal static bool ReflectArtwork(SlideObject item) =>
        (item.Kind is SlideObjectKind.Image or SlideObjectKind.Line || item.Kind == SlideObjectKind.Media && item.AssetId is not null) &&
        (item.FlipHorizontal || item.FlipVertical);

    internal static (double X, double Y) Rotate(double x, double y, double angle)
    {
        if (angle % 360 == 0) return (x, y);
        var (sin, cos) = Math.SinCos(angle % 360 * Math.PI / 180);
        return (x * cos - y * sin, x * sin + y * cos);
    }

    // Use DrawingML precision so saving a rotation at a quadrant boundary preserves its scale axes.
    internal static bool SwapsScaleAxes(double rotation) => NormalizeAngle(Math.Round(rotation % 360 * 60_000) / 60_000)
        is >= 45 and < 135 or >= 225 and < 315;

    internal static double NormalizeAngle(double angle) => (angle % 360 + 360) % 360;
}
