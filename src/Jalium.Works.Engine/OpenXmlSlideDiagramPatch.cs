using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace DiagramDrawing = "http://schemas.microsoft.com/office/drawing/2008/diagram";

    private static PresentationDiagramSource? InspectDiagramSource(PackageReader package, string part, XElement model,
        Dictionary<string, XElement> fields, SlideDiagram diagram, string? root, string identity)
    {
        // PowerPoint may keep a second, explicit diagram drawing. Never update only one copy of a label.
        var drawings = package.DrawingRelationships(part).Where(r => r.Type.EndsWith("/diagramDrawing", StringComparison.Ordinal)).ToArray();
        string? drawingPart = null;
        var drawingText = new Dictionary<string, Dictionary<string, PresentationTextSource>>(StringComparer.Ordinal);
        var labels = diagram.Nodes.ToDictionary(n => n.SourceId!, n => n.Text, StringComparer.Ordinal);
        if (drawings.Length != 0 || model.Descendants(DiagramDrawing + "dataModelExt").Any())
        {
            if (drawings is not [{ External: false } drawing] || !package.IsExclusivelyRelated(drawing.Target) ||
                model.Descendants(DiagramDrawing + "dataModelExt").Any(e => Attr(e, "relId") != drawing.Id) ||
                package.TryXml(drawing.Target) is not { } cached || cached.Name != DiagramDrawing + "drawing") return null;
            drawingPart = drawing.Target;
            var assoc = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var point in model.Element(DiagramMl + "ptLst")!.Elements(DiagramMl + "pt"))
            {
                if (Attr(point, "type") == "pres" && Attr(point, "modelId") is { } key &&
                    Attr(point.Element(DiagramMl + "prSet"), "presAssocID") is { } owner && fields.ContainsKey(owner))
                    assoc[key] = owner;
            }
            foreach (var link in model.Element(DiagramMl + "cxnLst")?.Elements(DiagramMl + "cxn") ?? [])
            {
                if (Attr(link, "type") == "presOf" && Attr(link, "srcId") is { } src && fields.ContainsKey(src) &&
                    Attr(link, "destId") is { } dest)
                {
                    if (assoc.TryGetValue(dest, out var other) && other != src) return null;
                    assoc[dest] = src;
                }
            }
            foreach (var shape in cached.Descendants(DiagramDrawing + "sp"))
            {
                var body = shape.Element(DiagramDrawing + "txBody");
                if (body is null) continue;
                if (Attr(shape, "modelId") is not { } displayKey) return null;
                string key = assoc.GetValueOrDefault(displayKey, displayKey);
                if (!labels.TryGetValue(key, out var text))
                {
                    if (!string.IsNullOrWhiteSpace(DiagramLabel(body))) return null;
                    continue;
                }
                if (InspectPresentationText(body, PresentationTextEdit.Paragraphs(text)) is not { } textSource) return null;
                if (!drawingText.TryGetValue(key, out var copies)) drawingText[key] = copies = new(StringComparer.Ordinal);
                if (!copies.TryAdd(displayKey, textSource)) return null;
            }
        }

        var points = ImmutableDictionary.CreateBuilder<string, DiagramTextSource>(StringComparer.Ordinal);
        foreach (var (key, point) in fields)
        {
            var body = point.Element(DiagramMl + "t");
            points.Add(key, new(InspectPresentationText(body, PresentationTextEdit.Paragraphs(labels[key])),
                body is null, drawingText.GetValueOrDefault(key)?.ToImmutableDictionary()));
        }
        bool simple = root is not null && drawingPart is null && package.RelationshipTypes(part).Count == 0 &&
            model.Elements().All(e => e.Name.Namespace == DiagramMl && e.Name.LocalName is "ptLst" or "cxnLst" or "bg" or "whole") &&
            model.Element(DiagramMl + "ptLst")!.Elements().All(point => point.Name == DiagramMl + "pt" &&
                Attr(point, "type") is null or "node" or "asst" or "doc") &&
            model.Element(DiagramMl + "cxnLst") is { } list && list.Elements().All(link =>
                link.Name == DiagramMl + "cxn" && Attr(link, "type") is null or "parOf" && !link.HasElements &&
                link.Attributes().All(a => a.IsNamespaceDeclaration || a.Name.Namespace == XNamespace.None &&
                    a.Name.LocalName is "modelId" or "type" or "srcId" or "destId" or "srcOrd" or "destOrd")) &&
            !model.Descendants(DiagramMl + "extLst").Any() &&
            !model.Descendants().Attributes().Any(a => a.Name.Namespace == R);
        return new(part, drawingPart, root, identity[(identity.LastIndexOf(':') + 1)..], simple, points.ToImmutable());
    }

    private static void PatchDiagram(PackageReader package, Dictionary<string, XElement> parts, string slidePart, int slideIndex,
        XElement element, XElement identities, PresentationDiagramEdit edit)
    {
        var source = edit.Source;
        if (DiagramElement(element) is not { } refs || DiagramPart(package, slidePart, refs, "dm", "diagramData") != source.Part ||
            !package.IsExclusivelyRelated(source.Part)) throw InvalidPresentationPatch();
        var model = PackageXml(package, parts, source.Part);
        var list = model.Element(DiagramMl + "ptLst") ?? throw InvalidPresentationPatch();
        var points = list.Elements(DiagramMl + "pt").ToDictionary(point => Attr(point, "modelId") ?? throw InvalidPresentationPatch());
        Dictionary<string, XElement>? cache = null;
        if (source.DrawingPart is { } drawing)
        {
            if (!package.IsExclusivelyRelated(drawing) || !package.DrawingRelationships(source.Part)
                .Any(r => !r.External && r.Target == drawing && r.Type.EndsWith("/diagramDrawing", StringComparison.Ordinal)))
                throw InvalidPresentationPatch();
            cache = PackageXml(package, parts, drawing).Descendants(DiagramDrawing + "sp")
                .Where(s => s.Element(DiagramDrawing + "txBody") is not null)
                .ToDictionary(s => Attr(s, "modelId") ?? throw InvalidPresentationPatch());
        }
        foreach (var change in edit.Labels)
        {
            package.CheckCancellation();
            if (!points.TryGetValue(change.Key, out var point)) throw InvalidPresentationPatch();
            if (change.Empty)
            {
                if (point.Element(DiagramMl + "t") is not null) throw InvalidPresentationPatch();
                var text = DiagramText(change.Text.After);
                if (point.Element(DiagramMl + "extLst") is { } ext) ext.AddBeforeSelf(text);
                else point.Add(text);
            }
            else PatchDrawingTextBody(point.Element(DiagramMl + "t"), change.Text, package.Cancellation);
            foreach (string key in change.DrawingKeys)
                PatchDrawingTextBody(cache?.GetValueOrDefault(key)?.Element(DiagramDrawing + "txBody"), change.Text, package.Cancellation);
        }
        if (!edit.Structural) return;
        if (!source.CanRebuild || source.Root is not { } root || model.Element(DiagramMl + "cxnLst") is not { } links)
            throw InvalidPresentationPatch();
        var updated = edit.After.Nodes.ToDictionary(n => n.Id, PresentationDiagramSource.Key);
        var retained = updated.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var node in edit.Before.Nodes)
        {
            string key = PresentationDiagramSource.Key(node);
            if (!retained.Contains(key)) points[key].Remove();
        }
        var oldLinks = links.Elements(DiagramMl + "cxn").ToDictionary(c => Attr(c, "destId") ?? throw InvalidPresentationPatch());
        links.RemoveNodes();
        var orders = new Dictionary<string, int>(StringComparer.Ordinal);
        var identityIndex = identities.Elements(Id + "object").ToDictionary(x => Attr(x, "key") ?? throw InvalidPresentationPatch());
        foreach (var node in edit.After.Nodes)
        {
            package.CheckCancellation();
            string key = updated[node.Id], parent = node.ParentId is { } owner ? updated[owner] : root;
            if (!points.TryGetValue(key, out var point))
            {
                point = new XElement(DiagramMl + "pt", new XAttribute("modelId", key),
                    DiagramText(PresentationTextEdit.Paragraphs(node.Text)));
                list.Add(point);
                string name = $"slide:{slideIndex}:shape:{source.ShapeIndex}:point:{key}";
                if (identityIndex.TryGetValue(name, out var entry)) entry.SetAttributeValue("id", node.Id);
                else identities.Add(new XElement(Id + "object", new XAttribute("key", name), new XAttribute("id", node.Id)));
            }
            point.SetAttributeValue("type", node.Assistant ? "asst" : "node");
            int order = orders.GetValueOrDefault(parent);
            orders[parent] = order + 1;
            var link = oldLinks.GetValueOrDefault(key) ?? new XElement(DiagramMl + "cxn",
                new XAttribute("modelId", Guid.NewGuid().ToString("B").ToUpperInvariant()), new XAttribute("type", "parOf"));
            link.SetAttributeValue("srcId", parent);
            link.SetAttributeValue("destId", key);
            link.SetAttributeValue("srcOrd", order);
            link.SetAttributeValue("destOrd", 0);
            links.Add(link);
        }
    }

    private static XElement DiagramText(ImmutableArray<string> lines) => new(DiagramMl + "t",
        new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
        lines.Select(line => new XElement(A + "p", new XElement(A + "r", new XElement(A + "t", line)))));
}
