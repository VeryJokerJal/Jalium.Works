using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static SlideConnector? ReadPresentationConnector(XElement shape, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices, out bool editable)
    {
        editable = false;
        if (shape.Name.LocalName != "cxnSp") return null;

        var geometry = Child(Child(shape, "spPr"), "prstGeom");
        SlideConnectorKind? kind = Attr(geometry, "prst") switch
        {
            "line" or "straightConnector1" => SlideConnectorKind.Straight,
            "bentConnector2" => SlideConnectorKind.Elbow,
            "bentConnector3" => SlideConnectorKind.OffsetElbow,
            _ => null
        };
        var location = ConnectorLocation(part, shape);
        if (kind is not { } supported || geometry is null)
        {
            notices.Add(Loss("PPT-CONNECTOR-GEOMETRY", location, "未识别的连接线走向或自定义路径将显示为普通直线。"));
            return null;
        }

        int bend = 50_000;
        var guides = Child(geometry, "avLst")?.Elements().Take(2).ToArray() ?? [];
        bool knownBend = guides.Length == 0 || supported == SlideConnectorKind.OffsetElbow &&
            guides is [var guide] && guide.Name == geometry.Name.Namespace + "gd" &&
            Attr(guide, "name") == "adj1" && Attr(guide, "fmla") is { } formula &&
            formula.StartsWith("val ", StringComparison.Ordinal) &&
            int.TryParse(formula.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out bend) &&
            bend is >= -SlideConnector.MaximumBendAdjustment and <= SlideConnector.MaximumBendAdjustment;
        if (!knownBend)
        {
            notices.Add(Loss("PPT-CONNECTOR-GEOMETRY", location, "连接线的转折调整超出支持范围，已使用默认转折。"));
            bend = 50_000;
        }
        if (Child(Child(shape, "spPr"), "ln")?.Elements().Any(element =>
            element.Name.LocalName is not ("solidFill" or "noFill")) == true)
            notices.Add(Loss("PPT-CONNECTOR-LINE", location, "连接线的箭头、虚线或其他高级线条格式仅随源文件保留。"));

        var parameters = geometry.Elements().Take(2).ToArray();
        editable = knownBend && ConnectorProperties(shape) is not null && !geometry.Attributes()
            .Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != "prst") &&
            (parameters.Length == 0 || parameters is [var adjustments] &&
                adjustments.Name == geometry.Name.Namespace + "avLst" &&
                adjustments.Attributes().All(attribute => attribute.IsNamespaceDeclaration) &&
                guides.All(guide => !guide.HasElements && guide.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
                    attribute.Name.Namespace == XNamespace.None && attribute.Name.LocalName is "name" or "fmla")));
        return new(supported, BendAdjustment: bend);
    }

    private static ImmutableArray<SlideObject> ResolvePresentationConnectors(ImmutableArray<SlideObject> objects,
        IReadOnlyDictionary<Guid, XElement> connectors, IReadOnlyDictionary<uint, Guid> nativeIds, IReadOnlySet<Guid> sites,
        ImmutableDictionary<Guid, PresentationSourceShape>.Builder sources, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        return connectors.Count == 0 ? objects : Resolve(objects);

        ImmutableArray<SlideObject> Resolve(ImmutableArray<SlideObject> siblings)
        {
            var byId = siblings.Any(item => item.Connector is not null) ? siblings.ToDictionary(item => item.Id) : null;
            ImmutableArray<SlideObject>.Builder? rewritten = null;
            for (int index = 0; index < siblings.Length; index++)
            {
                var item = siblings[index];
                var updated = item;
                if (item.Group is { } group)
                {
                    var children = Resolve(group.Children);
                    if (children != group.Children) updated = item with { Group = group with { Children = children } };
                }
                if (item.Connector is { } connector && connectors.TryGetValue(item.Id, out var native))
                {
                    var properties = ConnectorProperties(native);
                    var drawing = Child(Child(native, "spPr"), "prstGeom")!.Name.Namespace;
                    bool invalid = properties is null && native.Descendants().Any(element =>
                        element.Name == drawing + "stCxn" || element.Name == drawing + "endCxn");
                    var start = ReadAnchor("stCxn");
                    var end = ReadAnchor("endCxn");
                    if (invalid)
                    {
                        notices.Add(Loss("PPT-CONNECTOR-ANCHOR", ConnectorLocation(part, native),
                            "部分连接端点跨组合、指向未识别的对象或使用不受支持的连接点，已作为自由端点显示。"));
                        if (sources.TryGetValue(item.Id, out var source)) sources[item.Id] = source with { ConnectorEditable = false };
                    }
                    if (start is not null || end is not null)
                        updated = item with { Connector = connector with { Start = start, End = end } };

                    SlideConnectorAnchor? ReadAnchor(string name)
                    {
                        var markers = Items(properties, name).Take(2).ToArray();
                        if (markers.Length == 0) return null;
                        if (markers is [var marker] && marker.Name == drawing + name && !marker.HasElements &&
                            marker.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
                                attribute.Name.Namespace == XNamespace.None && attribute.Name.LocalName is "id" or "idx") &&
                            uint.TryParse(Attr(marker, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out uint nativeId) &&
                            int.TryParse(Attr(marker, "idx"), NumberStyles.None, CultureInfo.InvariantCulture, out int site) &&
                            nativeIds.TryGetValue(nativeId, out Guid targetId) && targetId != item.Id && sites.Contains(targetId) &&
                            byId!.TryGetValue(targetId, out var target) && SlideConnectorGeometry.TryConnectionSite(target, site, out _))
                            return new(targetId, site);
                        invalid = true;
                        return null;
                    }
                }
                if (!ReferenceEquals(item, updated)) (rewritten ??= siblings.ToBuilder())[index] = updated;
            }
            return rewritten?.MoveToImmutable() ?? siblings;
        }
    }

    private static XElement WritePresentationConnector(SlideObject item, SlideConnector connector, int id, XElement? action,
        IReadOnlyDictionary<Guid, int> nativeIds)
    {
        return new XElement(P + "cxnSp",
            new XElement(P + "nvCxnSpPr",
                new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"Connector {id - 1}"), action),
                new XElement(P + "cNvCxnSpPr", WriteAnchor("stCxn", connector.Start), WriteAnchor("endCxn", connector.End)),
                new XElement(P + "nvPr")),
            new XElement(P + "spPr",
                DesignTransform(item.Bounds, item.Rotation == 0 ? null : item.Rotation, item.FlipHorizontal, item.FlipVertical),
                new XElement(A + "prstGeom", new XAttribute("prst", ConnectorPreset(connector.Kind)), ConnectorAdjustments(A, connector)),
                new XElement(A + "ln", DesignFill(item.Design?.Line ?? new SlidePaint(item.Stroke ?? item.Color))),
                item.Effects?.Elements()));

        XElement? WriteAnchor(string name, SlideConnectorAnchor? anchor) => anchor is { } endpoint
            ? ConnectorReference(A, name, (uint)nativeIds[endpoint.ShapeId], endpoint.Site) : null;
    }

    private static XElement ConnectorReference(XNamespace drawing, string name, uint nativeId, int site) =>
        new(drawing + name, new XAttribute("id", nativeId), new XAttribute("idx", site));

    private static void PatchPresentationConnector(XElement shape, PresentationConnectorEdit edit,
        IReadOnlyDictionary<uint, XElement> nativeShapes)
    {
        var geometry = Child(Child(shape, "spPr"), "prstGeom") ?? throw InvalidPresentationPatch();
        var properties = ConnectorProperties(shape) ?? throw InvalidPresentationPatch();
        var drawing = geometry.Name.Namespace;
        if (edit.Before.Kind != edit.After.Kind)
            geometry.SetAttributeValue("prst", ConnectorPreset(edit.After.Kind));
        if (edit.Before.Kind != edit.After.Kind || edit.Before.BendAdjustment != edit.After.BendAdjustment)
        {
            var adjustments = ConnectorAdjustments(drawing, edit.After);
            if (geometry.Element(drawing + "avLst") is { } previous) previous.ReplaceWith(adjustments);
            else geometry.Add(adjustments);
        }
        if (edit.Before.Start != edit.After.Start) PatchReference("stCxn", edit.Start);
        if (edit.Before.End != edit.After.End) PatchReference("endCxn", edit.End);

        void PatchReference(string name, PresentationConnectorReference? reference)
        {
            var previous = properties.Element(drawing + name);
            if (reference is null)
            {
                previous?.Remove();
                return;
            }
            if (!nativeShapes.TryGetValue(reference.NativeId, out var target) ||
                !ReferenceEquals(target.Parent, shape.Parent) || ReferenceEquals(target, shape))
                throw InvalidPresentationPatch();
            var marker = ConnectorReference(drawing, name, reference.NativeId, reference.Site);
            if (previous is not null) previous.ReplaceWith(marker);
            else if (((name == "stCxn" ? properties.Element(drawing + "endCxn") : null) ??
                properties.Element(drawing + "extLst")) is { } following)
                following.AddBeforeSelf(marker);
            else properties.Add(marker);
        }
    }

    private static XElement? ConnectorProperties(XElement shape) =>
        shape.Element(shape.Name.Namespace + "nvCxnSpPr")?.Element(shape.Name.Namespace + "cNvCxnSpPr");

    private static bool HasNativeConnectionSites(XElement shape, SlideObjectKind kind)
    {
        if (kind is not (SlideObjectKind.Rectangle or SlideObjectKind.Text or SlideObjectKind.Ellipse)) return false;
        var properties = Child(shape, "spPr");
        return Child(properties, "custGeom") is null && Attr(Child(properties, "prstGeom"), "prst") is null or "rect" or "ellipse";
    }

    private static string ConnectorLocation(string part, XElement shape) =>
        NativePresentationShapeId(shape) is { } id ? $"{part}#shape-{id}" : part;

    private static string ConnectorPreset(SlideConnectorKind kind) => kind switch
    {
        SlideConnectorKind.Straight => "straightConnector1",
        SlideConnectorKind.Elbow => "bentConnector2",
        SlideConnectorKind.OffsetElbow => "bentConnector3",
        _ => throw new InvalidDataException("无效的连接线类型。")
    };

    private static XElement ConnectorAdjustments(XNamespace drawing, SlideConnector connector) =>
        new(drawing + "avLst", connector.Kind == SlideConnectorKind.OffsetElbow && connector.BendAdjustment != 50_000
            ? new XElement(drawing + "gd", new XAttribute("name", "adj1"),
                new XAttribute("fmla", FormattableString.Invariant($"val {connector.BendAdjustment}"))) : null);
}
