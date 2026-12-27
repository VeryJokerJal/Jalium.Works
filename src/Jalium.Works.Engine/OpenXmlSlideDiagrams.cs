using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace DiagramMl = "http://schemas.openxmlformats.org/drawingml/2006/diagram";
    private static readonly XNamespace DiagramExtension = "urn:jalium-works:slide-diagram:1";

    private static XElement? DiagramElement(XElement shape) => shape.Name == P + "graphicFrame"
        ? shape.Element(A + "graphic")?.Element(A + "graphicData")?.Element(DiagramMl + "relIds") : null;

    private static string? DiagramPart(PackageReader package, string owner, XElement references, string key, string type) =>
        (string?)references.Attribute(R + key) is { Length: > 0 } id ? package.Related(owner, type, id) : null;

    private static SlideObject ReadSlideDiagram(PackageReader package, string slidePart, XElement references,
        string identity, Guid id, LogicalBounds bounds, Guid slideId, ImmutableArray<CompatibilityNotice>.Builder notices,
        bool unique, out PresentationDiagramSource? source)
    {
        source = null;
        string? part = DiagramPart(package, slidePart, references, "dm", "diagramData");
        var labels = new List<string>();
        try
        {
            if (part is null || package.TryXml(part) is not { } model || model.Name != DiagramMl + "dataModel" ||
                model.Element(DiagramMl + "ptLst") is not { } points)
                throw new InvalidDataException("图示数据部件不可读。");
            string? layoutPart = DiagramPart(package, slidePart, references, "lo", "diagramLayout");
            var layout = layoutPart is null ? null : package.TryXml(layoutPart);
            string? layoutId = Attr(layout, "uniqueId");
            var nodes = new Dictionary<string, SlideDiagramNode>(StringComparer.Ordinal);
            var fields = new Dictionary<string, XElement>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            string? root = null;
            foreach (var point in points.Elements(DiagramMl + "pt"))
            {
                package.CheckCancellation();
                if (Attr(point, "modelId") is not { Length: > 0 and <= 128 } key || !keys.Add(key) ||
                    keys.Count > 16 * SlideDiagram.MaximumNodes)
                    throw new InvalidDataException("图示包含无效或过多的原始节点。");
                string kind = Attr(point, "type") ?? "node";
                if (kind == "doc")
                {
                    if (root is not null) throw new InvalidDataException("图示包含多个文档根。");
                    root = key;
                    continue;
                }
                if (kind is not ("node" or "asst")) continue;
                if (nodes.Count >= SlideDiagram.MaximumNodes) throw new InvalidDataException("图示超过可编辑节点上限。");
                string text = DiagramLabel(point.Element(DiagramMl + "t"));
                if (text.Length > SlideDiagram.MaximumLabelLength) throw new InvalidDataException("图示节点的文字过长。");
                if (!string.IsNullOrWhiteSpace(text) && labels.Count < 8) labels.Add(text);
                nodes.Add(key, new(package.Identity($"{identity}:point:{key}"), text, SourceId: key, Assistant: kind == "asst"));
                fields.Add(key, point);
            }

            if (nodes.Count == 0) throw new InvalidDataException("图示中没有可读取的文字节点。");
            var edges = new Dictionary<string, List<(uint Order, string Key)>>(StringComparer.Ordinal);
            var attached = new HashSet<string>(StringComparer.Ordinal);
            int connections = 0;
            foreach (var cxn in model.Element(DiagramMl + "cxnLst")?.Elements(DiagramMl + "cxn") ?? [])
            {
                if (++connections > 24 * SlideDiagram.MaximumNodes) throw new InvalidDataException("图示连接数超出范围。");
                if (Attr(cxn, "type") is not (null or "parOf")) continue;
                if (Attr(cxn, "srcId") is not { } parent || Attr(cxn, "destId") is not { } child ||
                    parent != root && !nodes.ContainsKey(parent) || !nodes.ContainsKey(child) || !attached.Add(child))
                    throw new InvalidDataException("图示的父子关系缺失或重复。");
                if (!edges.TryGetValue(parent, out var children)) edges.Add(parent, children = []);
                _ = uint.TryParse(Attr(cxn, "srcOrd"), NumberStyles.None, CultureInfo.InvariantCulture, out uint order);
                children.Add((order, child));
            }

            var ordered = ImmutableArray.CreateBuilder<SlideDiagramNode>(nodes.Count);
            if (root is not null) Visit(root, null, 0);
            foreach (var key in nodes.Keys.Where(key => !attached.Contains(key)))
            {
                ordered.Add(nodes[key]);
                Visit(key, nodes[key].Id, 1);
            }
            if (ordered.Count != nodes.Count) throw new InvalidDataException("图示中存在循环引用。");

            var (arrangement, fallback) = DiagramLayout(layout, layoutId);
            var diagram = new SlideDiagram(arrangement, ordered.MoveToImmutable(), layoutId, fallback);
            var shape = diagram.ToShape(id, bounds, "SmartArt 图示");
            if (unique && package.IsExclusivelyRelated(part))
                source = InspectDiagramSource(package, part, model, fields, diagram, root, identity);
            notices.Add(Loss(fallback ? "PPT-DIAGRAM-LAYOUT" : "PPT-DIAGRAM-STYLE", part, fallback
                ? "未识别此 SmartArt 布局，已按层级显示。原生布局和样式随源包保留，兼容副本使用可编辑组合。"
                : "已载入 SmartArt 的文字和节点关系。原生样式随源包保留，兼容副本使用可编辑组合。")
                with { Targets = [new(slideId, id)] });
            return shape;

            void Visit(string key, Guid? parentId, int depth)
            {
                if (!edges.TryGetValue(key, out var children)) return;
                if (depth >= SlideDiagram.MaximumLevels) throw new InvalidDataException("图示的层级过深。");
                foreach (var child in children.OrderBy(entry => entry.Order))
                {
                    var node = nodes[child.Key] with { ParentId = parentId };
                    ordered.Add(node);
                    Visit(child.Key, node.Id, depth + 1);
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or XmlException)
        {
            notices.Add(Loss("PPT-DIAGRAM-PREVIEW", part ?? slidePart, error.Message + " 已显示可读文字或图示占位符。")
                with { Targets = [new(slideId, id)] });
            return new SlideObject(id, SlideObjectKind.Rectangle, bounds, labels.Count == 0 ? "无法读取的图示" : string.Join("\n", labels),
                16, "#403A78", "#F1EFFF", Stroke: "#B8B4D5", Alignment: ParagraphAlignment.Center)
            { TextBox = new(6, 4, 6, 4, SlideTextAnchor.Center, Fit: SlideTextFit.ShrinkText) };
        }
    }

    private static string DiagramLabel(XElement? body) => string.Join('\n', Items(body, "p").Select(PrintParagraph));

    private static (SlideDiagramLayout Layout, bool Fallback) DiagramLayout(XElement? layout, string? layoutId)
    {
        string key = (layoutId ?? "").ToLowerInvariant();
        if (key.Contains("horiz") && (key.Contains("hier") || key.Contains("orgchart")))
            return (SlideDiagramLayout.HorizontalTree, false);
        if (key.Contains("hierarchy") || key.Contains("orgchart")) return (SlideDiagramLayout.Hierarchy, false);
        if (key.Contains("cycle") || key.Contains("ring")) return (SlideDiagramLayout.Cycle, false);
        if (key.Contains("process") || key.Contains("chevron")) return (SlideDiagramLayout.Process, false);
        if (key.Contains("matrix") || key.Contains("grid") || key.Contains("list")) return (SlideDiagramLayout.Grid, false);
        var algorithms = (layout?.Descendants(DiagramMl + "alg") ?? []).Select(a => Attr(a, "type")).ToHashSet();
        if (algorithms.Contains("hierRoot") || algorithms.Contains("hierChild")) return (SlideDiagramLayout.Hierarchy, false);
        if (algorithms.Contains("cycle")) return (SlideDiagramLayout.Cycle, false);
        if (algorithms.Contains("snake")) return (SlideDiagramLayout.Grid, false);
        if (algorithms.Contains("lin")) return (SlideDiagramLayout.Process, false);
        return (SlideDiagramLayout.Hierarchy, true);
    }

    // Shape numbers, rather than ordinal positions or document GUIDs, survive a native layer reordering.
    private static XElement? WriteDiagramExtension(SlideObjectGroup group, XElement[] children)
    {
        if (group.Diagram is not { } definition) return null;
        var numbers = group.Children.Select((item, i) => (item.Id, NativeId: NativePresentationShapeId(children[i])))
            .ToDictionary(entry => entry.Id, entry => entry.NativeId ?? throw new InvalidDataException("无法保存图示形状标识。"));
        return new XElement(P + "extLst", new XElement(P + "ext", new XAttribute("uri", DiagramExtension.NamespaceName),
            new XElement(DiagramExtension + "diagram", new XAttribute("layout", definition.Layout),
                definition.SourceLayout is null ? null : new XAttribute("original", definition.SourceLayout),
                definition.UsesFallback ? new XAttribute("fallback", 1) : null,
                definition.Links.Select(link => new XElement(DiagramExtension + "node",
                    new XAttribute("shape", numbers[link.ShapeId]),
                    link.ParentId is { } parent ? new XAttribute("parent", numbers[parent]) : null,
                    link.SourceId is { } source ? new XAttribute("source", source) : null,
                    link.Assistant ? new XAttribute("assistant", 1) : null)))));
    }

    private static SlideObject ReadDiagramExtension(XElement native, SlideObject item, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var extension = Items(Child(native, "extLst"), "ext").FirstOrDefault(ext => Attr(ext, "uri") == DiagramExtension.NamespaceName);
        if (extension is null || item.Group is not { } group) return item;
        try
        {
            if (extension.Element(DiagramExtension + "diagram") is not { } diagram ||
                !Enum.TryParse<SlideDiagramLayout>(Attr(diagram, "layout"), out var layout) ||
                group.ChildBounds.Width <= 0 || group.ChildBounds.Height <= 0)
                throw new InvalidDataException();
            var children = native.Elements().Where(el => el.Name == P + "sp" || el.Name == P + "cxnSp").ToArray();
            if (children.Length != group.Children.Length) throw new InvalidDataException();
            var keys = new Dictionary<uint, Guid>();
            for (int i = 0; i < children.Length; i++)
                if (NativePresentationShapeId(children[i]) is not { } number || !keys.TryAdd(number, group.Children[i].Id))
                    throw new InvalidDataException();
            var links = diagram.Elements(DiagramExtension + "node").Take(SlideDiagram.MaximumNodes + 1)
                .Select(node => new SlideDiagramLink(Resolve(Attr(node, "shape")),
                    Attr(node, "parent") is { } parent ? Resolve(parent) : null,
                    Attr(node, "source"), Attr(node, "assistant") == "1")).ToImmutableArray();
            var definition = new SlideDiagramStructure(layout, links, Attr(diagram, "original"), Attr(diagram, "fallback") == "1");
            definition.Read(group);
            return item with { Group = group with { Diagram = definition } };

            Guid Resolve(string? key) => uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out uint number)
                && keys.TryGetValue(number, out Guid id) ? id : throw new InvalidDataException();
        }
        catch (InvalidDataException)
        {
            notices.Add(Loss("PPT-DIAGRAM-METADATA", part, "图示节点信息与当前形状不一致，已保留可编辑的原始组合。"));
            return item;
        }
    }
}
