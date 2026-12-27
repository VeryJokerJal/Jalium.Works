using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>The layout is independent of the outline. Switching layouts never changes a node's parent.</summary>
public enum SlideDiagramLayout { Hierarchy, HorizontalTree, Process, Cycle, Grid }

/// <summary>Identity is the owning child shape's id. SourceId identifies a point in an imported DrawingML diagram.</summary>
public sealed record SlideDiagramNode(Guid Id, string Text, Guid? ParentId = null, string? SourceId = null, bool Assistant = false);

public sealed record SlideDiagramLink(Guid ShapeId, Guid? ParentId, string? SourceId = null, bool Assistant = false);

/// <summary>Stores the ordered relationships without duplicating any of the shape text.</summary>
public sealed record SlideDiagramStructure(SlideDiagramLayout Layout, ImmutableArray<SlideDiagramLink> Links,
    string? SourceLayout = null, bool UsesFallback = false)
{
    internal SlideDiagram Read(SlideObjectGroup group)
    {
        if (Links.IsDefaultOrEmpty || Links.Length > SlideDiagram.MaximumNodes || group.Children.IsDefaultOrEmpty ||
            group.Children.Length > 2 * Links.Length)
            throw new InvalidDataException("图示的节点或连接数无效。");
        var shapes = new Dictionary<Guid, SlideObject>();
        foreach (var child in group.Children)
        {
            if (child?.Kind == SlideObjectKind.Line && child.Connector is not null) continue;
            if (child is not { Kind: SlideObjectKind.Rectangle or SlideObjectKind.Ellipse } || !shapes.TryAdd(child.Id, child))
                throw new InvalidDataException("图示只能包含节点和连接线。请先取消组合再添加其他对象。");
        }
        if (shapes.Count != Links.Length) throw new InvalidDataException("请在图示面板中增删节点。");
        var nodes = ImmutableArray.CreateBuilder<SlideDiagramNode>(Links.Length);
        foreach (var link in Links)
        {
            if (link is null || !shapes.Remove(link.ShapeId, out var shape))
                throw new InvalidDataException("图示引用了缺失或重复的节点。");
            nodes.Add(new(link.ShapeId, shape.Text, link.ParentId, link.SourceId, link.Assistant));
        }
        var diagram = new SlideDiagram(Layout, nodes.MoveToImmutable(), SourceLayout, UsesFallback);
        diagram.Validate();
        return diagram;
    }

    internal SlideDiagramStructure Remap(IReadOnlyDictionary<Guid, Guid> ids) => this with
    {
        Links = [.. Links.Select(link => link with
        {
            ShapeId = ids[link.ShapeId], ParentId = link.ParentId is { } parent ? ids[parent] : null
        })]
    };
}

/// <summary>A bounded, ordered forest in outline (preorder) order. A node's descendants always follow it.</summary>
public sealed record SlideDiagram(SlideDiagramLayout Layout, ImmutableArray<SlideDiagramNode> Nodes,
    string? SourceLayout = null, bool UsesFallback = false)
{
    public const int MaximumNodes = 256;
    public const int MaximumLevels = 32;
    public const int MaximumLabelLength = 4096;

    public static SlideDiagram FromShape(SlideObject item) => item.Group is { Diagram: { } diagram } group
        ? diagram.Read(group) : throw new ArgumentException("请选择图示组合。", nameof(item));

    public void Validate()
    {
        if (!Enum.IsDefined(Layout) || Nodes.IsDefaultOrEmpty || Nodes.Length > MaximumNodes ||
            SourceLayout is not null && !ValidString(SourceLayout, 1024))
            throw new InvalidDataException("图示布局无效或节点数超出范围。");
        var ids = new HashSet<Guid>();
        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        var ancestors = new List<Guid>();
        foreach (var node in Nodes)
        {
            if (node is null || node.Id == Guid.Empty || !ids.Add(node.Id) || !ValidString(node.Text, MaximumLabelLength) ||
                node.SourceId is { } key && (key.Length == 0 || !ValidString(key, 128) || !sourceIds.Add(key)))
                throw new InvalidDataException("图示节点的标识或文字无效。");
            if (node.ParentId is not { } parent) ancestors.Clear();
            else
            {
                int slot = ancestors.LastIndexOf(parent);
                if (slot < 0) throw new InvalidDataException("父节点必须在当前节点之前，子树应连续且不能循环引用。");
                ancestors.RemoveRange(slot + 1, ancestors.Count - slot - 1);
            }
            if (ancestors.Count >= MaximumLevels) throw new InvalidDataException("图示的层级过深。");
            ancestors.Add(node.Id);
        }
    }

    public int DepthOf(Guid id)
    {
        var node = Nodes[Index(id)];
        int depth = 0;
        while (node.ParentId is { } parent)
        {
            if (++depth >= MaximumLevels) throw new InvalidDataException("图示的层级无效。");
            node = Nodes[Index(parent)];
        }
        return depth;
    }

    public SlideDiagram Rename(Guid id, string text)
    {
        int index = Index(id);
        return Checked(Nodes.SetItem(index, Nodes[index] with { Text = text }));
    }

    /// <summary>Adds a root or a child. Specify a sibling to insert directly after its whole subtree.</summary>
    public SlideDiagram Insert(SlideDiagramNode node, Guid? afterSiblingId = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        int index = node.ParentId is { } parent ? End(Index(parent)) : Nodes.Length;
        if (afterSiblingId is { } sibling)
        {
            int slot = Index(sibling);
            if (Nodes[slot].ParentId != node.ParentId) throw new InvalidDataException("插入位置必须与新节点同级。");
            index = End(slot);
        }
        return Checked(Nodes.Insert(index, node));
    }

    /// <summary>Promotes direct children by default. Deleting a whole subtree requires an explicit choice.</summary>
    public SlideDiagram Remove(Guid id, bool includeDescendants = false)
    {
        int index = Index(id);
        var remaining = includeDescendants ? Nodes.RemoveRange(index, End(index) - index)
            : Nodes.RemoveAt(index).Select(n => n.ParentId == id ? n with { ParentId = Nodes[index].ParentId } : n).ToImmutableArray();
        if (remaining.IsEmpty) throw new InvalidDataException("图示至少保留一个节点。要删除整个图示，请删除组合。");
        return Checked(remaining);
    }

    public SlideDiagram Move(Guid id, Guid? parentId, Guid? beforeSiblingId = null)
    {
        int start = Index(id), end = End(start);
        if (parentId is { } target && Index(target) is var slot && slot >= start && slot < end)
            throw new InvalidDataException("节点不能移动到自己或自己的下级中。");
        int destination = parentId is { } parent ? End(Index(parent)) : Nodes.Length;
        if (beforeSiblingId is { } sibling)
        {
            destination = Index(sibling);
            if (Nodes[destination].ParentId != parentId || destination >= start && destination < end)
                throw new InvalidDataException("目标位置必须是其他同级节点。");
        }
        var branch = Nodes[start..end].SetItem(0, Nodes[start] with { ParentId = parentId });
        if (destination > start) destination -= branch.Length;
        return Checked(Nodes.RemoveRange(start, branch.Length).InsertRange(destination, branch));
    }

    public SlideDiagram ChangeLayout(SlideDiagramLayout layout) => layout == Layout ? this
        : Enum.IsDefined(layout) ? this with { Layout = layout, SourceLayout = null, UsesFallback = false }
        : throw new ArgumentOutOfRangeException(nameof(layout));

    public SlideObject ToShape(Guid objectId, LogicalBounds bounds, string name = "图示")
    {
        Validate();
        if (objectId == Guid.Empty || !SlideObjectTree.ValidFrame(bounds) || bounds.Width <= 0 || bounds.Height <= 0 ||
            !SlideObjectTree.ValidName(name) || Nodes.Any(node => node.Id == objectId))
            throw new InvalidDataException("图示标识、名称或外框无效。");
        var local = new LogicalBounds(0, 0, bounds.Width, bounds.Height);
        return new SlideObject(objectId, SlideObjectKind.Group, bounds)
        {
            Group = SlideDiagramDrawing.Build(objectId, name, local, this, null)
        };
    }

    internal SlideDiagramStructure Structure() => new(Layout,
        [.. Nodes.Select(n => new SlideDiagramLink(n.Id, n.ParentId, n.SourceId, n.Assistant))], SourceLayout, UsesFallback);

    private static bool ValidString(string? text, int limit)
    {
        if (text is null || text.Length > limit) return false;
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }

    private SlideDiagram Checked(ImmutableArray<SlideDiagramNode> nodes)
    {
        var result = this with { Nodes = nodes };
        result.Validate();
        return result;
    }

    private int Index(Guid id)
    {
        for (int i = 0; i < Nodes.Length; i++) if (Nodes[i].Id == id) return i;
        throw new ArgumentException("图示中找不到该节点。", nameof(id));
    }

    private int End(int start)
    {
        int index = start + 1;
        var branch = new HashSet<Guid> { Nodes[start].Id };
        while (index < Nodes.Length && Nodes[index].ParentId is { } parent && branch.Contains(parent))
            branch.Add(Nodes[index++].Id);
        return index;
    }
}

/// <summary>Edits a whole diagram as one document revision, including its connectors and layout.</summary>
public sealed record SetSlideDiagram(Guid SlideId, Guid ObjectId, SlideDiagram Diagram) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SlideId, ObjectId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var (deck, slide) = SlideObjectTree.RequireSlide(document, SlideId);
        if (SlideObjectTree.Find(slide.Objects, ObjectId) is not { Source.Group: { Diagram: { } definition } group })
            throw new EditConflictException("图示已不存在。");
        ArgumentNullException.ThrowIfNull(Diagram);
        Diagram.Validate();
        var previous = definition.Read(group);
        if (previous with { Nodes = Diagram.Nodes } == Diagram && previous.Nodes.SequenceEqual(Diagram.Nodes)) return deck;
        var updated = SlideDiagramDrawing.Build(ObjectId, group.Name, group.ChildBounds, Diagram, group);
        var objects = SlideObjectTree.Map(slide.Objects, item => item.Id == ObjectId ? item with { Group = updated } : item);
        return new SetSlides(deck.Slides.Replace(slide, slide with { Objects = objects })).Apply(deck);
    }
}
