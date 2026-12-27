using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using DrawingObject = Jalium.Works.Engine.WorksheetDrawing;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed record WorksheetDrawingContent(ImmutableArray<WorksheetChart> Charts,
        ImmutableArray<DrawingObject> Drawings, ImmutableArray<WorksheetDrawingPassthrough> Passthrough)
    {
        internal static readonly WorksheetDrawingContent Empty = new([], [], []);
    }

    private sealed class WorksheetDrawingReadBudget
    {
        internal int Count, Charts;
        internal long Bytes;
    }

    private static WorksheetDrawingContent ReadWorksheetDrawing(PackageReader package, XElement worksheet, string sheetPart,
        int sheetIndex, WorksheetDrawingReadBudget budget, ImmutableArray<CompatibilityNotice>.Builder notices, bool chartSheet = false,
        PivotChartImport? pivotCharts = null, ImmutableArray<WorksheetEmbeddedObject> embedded = default)
    {
        if (Child(worksheet, "drawing") is not { } link) return WorksheetDrawingContent.Empty;
        if (RelationshipId(link) is not { } linkId || package.Related(sheetPart, "drawing", linkId) is not { } drawingPart ||
            package.TryXml(drawingPart) is not { } root || root.Name != WorksheetDrawing + "wsDr")
        {
            notices.Add(Loss("XLS-DRAWING", sheetPart, "找不到可读取的工作表绘图部件。"));
            return WorksheetDrawingContent.Empty;
        }
        var charts = ImmutableArray.CreateBuilder<WorksheetChart>();
        var editable = ImmutableArray.CreateBuilder<DrawingObject>();
        var preserved = ImmutableArray.CreateBuilder<WorksheetDrawingPassthrough>();
        int order = -1;
        foreach (var element in root.Elements())
        {
            package.CheckCancellation();
            order++;
            if (order >= 256 || budget.Count >= WorksheetDrawings.MaximumObjects)
            {
                notices.Add(Loss("XLS-DRAWING-LIMIT", drawingPart, "工作表绘图数量超出预算。"));
                break;
            }
            var anchor = NativeAnchor(element);
            bool hasExtended = element.Descendants(WorksheetAdvancedCharts.Cx + "chart").Any();
            bool print = Attr(Child(element, "clientData"), "fPrintsWithSheet") is not ("0" or "false");
            var frame = element.Element(WorksheetDrawing + "graphicFrame");
            var chartLink = frame?.Descendants(ChartXml + "chart").FirstOrDefault();
            if (anchor is not null && !hasExtended && chartLink is not null && charts.Count < (chartSheet ? 1 : WorkbookCharts.MaximumChartsPerSheet) &&
                budget.Charts < WorkbookCharts.MaximumCharts && RelationshipId(chartLink) is { } chartId &&
                package.Related(drawingPart, "chart", chartId) is { } chartPart && package.TryXml(chartPart) is { } chartXml &&
                ReadWorksheetChart(package, chartXml, chartPart, ChartIdentity(sheetIndex, order), anchor, print, notices, pivotCharts: pivotCharts) is { } chart)
            {
                var description = Attr(NonvisualProperties(frame!), "descr");
                var format = description is { Length: > 0 and <= 2048 } ?
                    (chart.Formatting ?? new WorksheetChartFormatting()) with { Description = description } : chart.Formatting;
                charts.Add(chart with { DrawingOrder = order, NativeNonvisualId = NonvisualId(frame!), Formatting = format });
                budget.Charts++;
                continue;
            }
            if (editable.Count + preserved.Count == WorksheetDrawings.MaximumObjectsPerSheet)
            {
                notices.Add(Loss("XLS-DRAWING-LIMIT", drawingPart, "工作表绘图数量超出预算。"));
                break;
            }
            bool objectShape = !embedded.IsDefaultOrEmpty && element.Descendants(WorksheetDrawing + "cNvPr").Any(properties =>
                uint.TryParse((string?)properties.Attribute("id"), out var shapeId) && embedded.Any(item => item.ShapeId == shapeId));
            if (anchor is not null && !hasExtended && !objectShape && TryReadWorksheetObject(package, element, drawingPart,
                    package.Identity(DrawingIdentity(sheetIndex, order)), anchor, print, order) is { } item &&
                budget.Bytes + (item.Picture?.Bytes.Length ?? 0) <= WorksheetDrawings.MaximumBytes)
            {
                editable.Add(item);
                budget.Count++;
                budget.Bytes += item.Picture?.Bytes.Length ?? 0;
                continue;
            }
            if (TryPreserveWorksheetObject(package, root, element, drawingPart,
                    package.Identity(PassthroughIdentity(sheetIndex, order)), order, anchor,
                    WorksheetDrawings.MaximumBytes - budget.Bytes, out long retainedBytes) is { } passthrough)
            {
                preserved.Add(passthrough);
                budget.Count++;
                budget.Bytes += retainedBytes;
                continue;
            }
            notices.Add(Loss("XLS-DRAWING-OBJECT", drawingPart, "绘图对象包含超出支持范围的内容或关系，需要在源文件中保留。"));
        }
        if (preserved.Count != 0)
        {
            var others = ImmutableArray.CreateBuilder<CompatibilityTarget>();
            foreach (var item in preserved)
            {
                var target = new CompatibilityTarget(package.Identity($"sheet:{sheetIndex}"), item.Id);
                if (WorksheetAdvancedCharts.Read(item) is not { } advanced)
                    others.Add(target);
                else
                    notices.Add(new("XLS-ADVANCED-CHART", drawingPart, CompatibilityImpact.Limited,
                        $"{advanced.Profile.Name}「{advanced.Title}」保留原始对象及资源。{advanced.PreviewDescription}")
                        { Targets = [target] });
            }
            if (others.Count > 0)
                notices.Add(new("XLS-DRAWING-PRESERVED", drawingPart, CompatibilityImpact.Limited, "原始绘图及其资源随工作簿保留。此类对象当前仅在兼容客户端显示。")
                    { Targets = others.ToImmutable() });
        }
        return new(charts.ToImmutable(), editable.ToImmutable(), preserved.ToImmutable());
    }

    private static DrawingObject? TryReadWorksheetObject(PackageReader package, XElement element, string drawingPart,
        Guid id, WorksheetChartAnchor anchor, bool print, int order)
    {
        var source = element.Elements().FirstOrDefault(child => child.Name == WorksheetDrawing + "pic" ||
            child.Name == WorksheetDrawing + "sp" || child.Name == WorksheetDrawing + "cxnSp");
        if (source is null || source.Elements().Any(child => child.Name.LocalName is not ("nvPicPr" or "nvSpPr" or "nvCxnSpPr" or
                "blipFill" or "spPr" or "txBody")) ||
            source.Descendants().Any(child => child.Name.LocalName is "stCxn" or "endCxn" or "hlinkHover" or "extLst"))
            return null;
        var specific = source.Element(WorksheetDrawing + "spPr");
        if (specific is null || specific.Elements().Any(child => child.Name != A + "xfrm" && child.Name != A + "prstGeom" &&
            child.Name != A + "solidFill" && child.Name != A + "noFill" && child.Name != A + "ln")) return null;
        if (specific.Descendants(A + "solidFill").Any(fill => fill.Element(A + "srgbClr") is null)) return null;
        var geometry = specific.Element(A + "prstGeom");
        if (geometry?.Elements(A + "avLst").Any(node => node.HasElements) == true) return null;
        var props = NonvisualProperties(source);
        var textbox = Attr(source.Element(WorksheetDrawing + "nvSpPr")?.Element(WorksheetDrawing + "cNvSpPr"), "txBox") is "1" or "true";
        var kind = source.Name.LocalName switch
        {
            "pic" when Attr(geometry, "prst") is "rect" or null => WorksheetDrawingKind.Picture,
            "cxnSp" when Attr(geometry, "prst") is "line" or "straightConnector1" or null => WorksheetDrawingKind.Line,
            "sp" when textbox && Attr(geometry, "prst") is "rect" or null => WorksheetDrawingKind.TextBox,
            "sp" when Attr(geometry, "prst") == "rect" => WorksheetDrawingKind.Rectangle,
            "sp" when Attr(geometry, "prst") == "ellipse" => WorksheetDrawingKind.Ellipse,
            "sp" when Attr(geometry, "prst") == "line" => WorksheetDrawingKind.Line,
            _ => (WorksheetDrawingKind)(-1)
        };
        if (!Enum.IsDefined(kind) || Attr(props, "hidden") is "1" or "true") return null;
        var hyperlink = props?.Element(A + "hlinkClick");
        string? url = null, externalId = null;
        if (hyperlink is not null)
        {
            externalId = RelationshipId(hyperlink);
            if (externalId is null || Attr(hyperlink, "action") is not null ||
                package.ExternalHyperlink(drawingPart, externalId) is not { } target || !WorksheetDrawings.SafeLink(target)) return null;
            url = target;
        }
        RasterAsset? picture = null;
        ImageCrop? crop = null;
        if (kind == WorksheetDrawingKind.Picture)
        {
            var fill = source.Element(WorksheetDrawing + "blipFill");
            var blip = fill?.Element(A + "blip");
            var stretch = fill?.Element(A + "stretch");
            if (blip is null || blip.HasElements || stretch is null || stretch.Element(A + "fillRect")?.HasAttributes == true ||
                EmbedId(blip) is not { } imageId || package.Related(drawingPart, "image", imageId) is not { } imagePart) return null;
            try { picture = package.ReadRaster(imagePart); }
            catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException) { return null; }
            if (fill!.Element(A + "srcRect") is { } rectangle)
            {
                crop = new(CropEdge("l"), CropEdge("t"), CropEdge("r"), CropEdge("b"));
                if (!crop.IsValid) return null;
                double CropEdge(string key) => double.TryParse(Attr(rectangle, key), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    ? value / 100_000 : Attr(rectangle, key) is null ? 0 : double.NaN;
            }
        }
        var shapeLine = specific.Element(A + "ln");
        if (shapeLine?.Elements().Any(child => child.Name != A + "solidFill" && child.Name != A + "noFill") == true)
            return null;
        var textBody = source.Element(WorksheetDrawing + "txBody");
        if (textBody?.Descendants().Any(node => node.Name is var name && (name == A + "fld" || name == A + "br" ||
                name == A + "hlinkClick" || name == A + "hlinkMouseOver")) == true) return null;
        string text = textBody is null ? "" : string.Join('\n', textBody.Elements(A + "p").Select(paragraph =>
            string.Concat(paragraph.Elements(A + "r").Select(run => run.Element(A + "t")?.Value))));
        var runs = textBody?.Descendants(A + "rPr").ToArray() ?? [];
        var textFormat = runs.FirstOrDefault();
        if (runs.Any(format => format.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                attribute.Name.LocalName is not ("sz" or "lang" or "altLang" or "dirty")) ||
            format.Elements().Any(child => child.Name != A + "solidFill" && child.Name != A + "noFill") ||
            Attr(format, "sz") != Attr(textFormat, "sz") || ReadDrawingColor(format, null) != ReadDrawingColor(textFormat, null)))
            return null;
        var transform = specific.Element(A + "xfrm");
        var drawing = new DrawingObject(id, Attr(props, "name") ?? $"绘图 {order + 1}", kind, anchor)
        {
            Picture = picture, Crop = crop, PrintWithSheet = print, DrawingOrder = order, NativeNonvisualId = NonvisualId(source),
            AlternateText = Attr(props, "descr"), Hyperlink = url, Text = text,
            Fill = ReadDrawingColor(specific, kind is WorksheetDrawingKind.Rectangle or WorksheetDrawingKind.Ellipse ? 0xFFDBEDE5u : null),
            Stroke = ReadDrawingColor(shapeLine, kind == WorksheetDrawingKind.Line ? 0xFF236349u : null),
            TextColor = ReadDrawingColor(textFormat, 0xFF243630u) ?? 0xFF243630u,
            FontSize = Integer(Attr(textFormat, "sz"), 1050) / 75d,
            StrokeWidth = TryLong(Attr(shapeLine, "w"), out long width) ? width / WorksheetGridLayout.EmusPerPixel : 1,
            Rotation = Integer(Attr(transform, "rot")) / 60_000d,
            FlipHorizontal = Attr(transform, "flipH") is "1" or "true", FlipVertical = Attr(transform, "flipV") is "1" or "true"
        };
        if (!WorksheetDrawings.Valid(drawing)) return null;
        if (externalId is not null) package.PreserveExternal(drawingPart, externalId);
        return drawing;
    }

    private static uint? ReadDrawingColor(XElement? parent, uint? fallback)
    {
        if (parent?.Element(A + "noFill") is not null) return null;
        var color = parent?.Element(A + "solidFill")?.Element(A + "srgbClr");
        return uint.TryParse(Attr(color, "val"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb)
            ? ((uint)Math.Round(Math.Clamp(Integer(Attr(color?.Element(A + "alpha"), "val"), 100_000), 0, 100_000) * 255d / 100_000) << 24) |
                (rgb & 0xFFFFFF) : fallback;
    }

    private static XElement? NonvisualProperties(XElement item) => item.Elements().FirstOrDefault()?.Element(WorksheetDrawing + "cNvPr");
    private static uint NonvisualId(XElement item) => uint.TryParse(Attr(NonvisualProperties(item), "id"),
        NumberStyles.None, CultureInfo.InvariantCulture, out uint id) ? id : 0;
    private static string DrawingIdentity(int sheet, int order) => $"sheet:{sheet}:drawing:{order}";
    private static string PassthroughIdentity(int sheet, int order) => $"sheet:{sheet}:drawing:passthrough:{order}";

    private static WorksheetDrawingPassthrough? TryPreserveWorksheetObject(PackageReader package, XElement root, XElement element,
        string drawingPart, Guid id, int order, WorksheetChartAnchor? anchor, long available, out long bytes)
    {
        bytes = 0;
        if (!(element.Name.Namespace == WorksheetDrawing && element.Name.LocalName is "oneCellAnchor" or "twoCellAnchor" or "absoluteAnchor" ||
            element.Name == XName.Get("AlternateContent", "http://schemas.openxmlformats.org/markup-compatibility/2006"))) return null;
        var copy = new XElement(element);
        foreach (var attribute in root.Attributes().Where(item => item.IsNamespaceDeclaration))
            if (copy.Attribute(attribute.Name) is null) copy.Add(new XAttribute(attribute));
        string source = copy.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        if (source.Length > WorksheetDrawings.MaximumObjectXml || source.Length * 2L > available) return null;
        var referenced = DrawingRelationshipAttributes(copy).Select(item => item.Value).ToHashSet(StringComparer.Ordinal);
        var pending = new Queue<WorksheetDrawingRelationship>();
        var parts = ImmutableArray.CreateBuilder<WorksheetDrawingPart>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = new List<(string Part, string Id)>();
        long retained = source.Length * 2L;
        try
        {
            var relations = package.DrawingRelationships(drawingPart, referenced);
            if (relations.Length != referenced.Count || !Accept(relations, drawingPart)) return null;
            while (pending.TryDequeue(out var edge))
            {
                package.CheckCancellation();
                string target = edge.Target;
                if (!visited.Add(target)) continue;
                if (visited.Count > WorksheetDrawings.MaximumPartsPerObject || !WorksheetDrawings.SafePartPath(target) ||
                    package.ContentTypeOf(target) is not { } type || !WorksheetDrawings.PassiveContentType(type)) return null;
                var raw = package.ReadEmbeddedPart(target, WorksheetDrawings.MaximumPartBytes);
                if ((retained += raw.Length) > available) return null;
                if (type.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)) _ = package.Xml(target);
                if (type.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase)) _ = SlideVisualAsset.ReadSvg(raw);
                var dependencies = package.DrawingRelationships(target);
                if (!Accept(dependencies, target)) return null;
                parts.Add(new(target, type, ImmutableArray.Create(raw), dependencies));
            }
            foreach (var link in links) package.PreserveExternal(link.Part, link.Id);
            bytes = retained;
            return new(id, order, source, relations, parts.ToImmutable(), anchor);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or System.Xml.XmlException)
        {
            return null;
        }

        bool Accept(ImmutableArray<WorksheetDrawingRelationship> dependencies, string origin)
        {
            if (dependencies.Length > WorksheetDrawings.MaximumPartsPerObject) return false;
            foreach (var edge in dependencies)
            {
                if (!WorksheetDrawings.PassiveRelationshipType(edge.Type)) return false;
                if (!edge.External) pending.Enqueue(edge);
                else
                {
                    if (!edge.Type.EndsWith("/hyperlink", StringComparison.Ordinal) || !WorksheetDrawings.SafeLink(edge.Target)) return false;
                    links.Add((origin, edge.Id));
                }
            }
            return true;
        }
    }

    private static IEnumerable<XAttribute> DrawingRelationshipAttributes(XElement root) => root.DescendantsAndSelf().Attributes()
        .Where(attribute => !attribute.IsNamespaceDeclaration &&
            (attribute.Name.Namespace == R || attribute.Name.NamespaceName == StrictRelationship.TrimEnd('/')));

    private static XElement? WriteWorksheetDrawing(PackageWriter package, Worksheet sheet, int sheetIndex,
        WorkbookCalculation calculation, List<(string Id, string Type, string Target)> sheetRelationships, ref int nextChartId,
        IEnumerable<(WorkbookSlicer Slicer, WorksheetSlicerView View)>? slicers = null, PivotChartExport? pivotCharts = null)
    {
        var slicerViews = slicers?.ToArray() ?? [];
        if (sheet.Charts.IsEmpty && sheet.Drawings.IsEmpty && sheet.DrawingPassthrough.IsEmpty && slicerViews.Length == 0) return null;
        string filename = $"drawing{sheetIndex + 1}.xml";
        string path = $"xl/drawings/{filename}";
        var local = new List<(string Id, string Type, string Target)>();
        var external = new List<(string Id, string Type, string Target)>();
        var root = new XElement(WorksheetDrawing + "wsDr", new XAttribute(XNamespace.Xmlns + "xdr", WorksheetDrawing),
            new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "c", ChartXml), new XAttribute(XNamespace.Xmlns + "r", R));
        var ordered = sheet.Charts.Select(chart => (chart.DrawingOrder, Chart: (WorksheetChart?)chart, Drawing: (DrawingObject?)null,
                Original: (WorksheetDrawingPassthrough?)null))
            .Concat(sheet.Drawings.Select(drawing => (drawing.DrawingOrder, Chart: (WorksheetChart?)null, Drawing: (DrawingObject?)drawing,
                Original: (WorksheetDrawingPassthrough?)null)))
            .Concat(sheet.DrawingPassthrough.Select(original => (original.DrawingOrder, Chart: (WorksheetChart?)null, Drawing: (DrawingObject?)null,
                Original: (WorksheetDrawingPassthrough?)original)))
            .OrderBy(entry => entry.DrawingOrder).ToArray();
        var originals = sheet.DrawingPassthrough.ToDictionary(item => item.Id, item => XElement.Parse(item.Xml, LoadOptions.PreserveWhitespace));
        var claimed = originals.Values.SelectMany(item => item.Descendants(WorksheetDrawing + "cNvPr"))
            .Select(item => uint.TryParse(Attr(item, "id"), out uint id) ? id : 0u).ToHashSet();
        var preferred = ordered.Select(item => item.Chart?.NativeNonvisualId ?? item.Drawing?.NativeNonvisualId ?? 0).ToHashSet();
        uint nextNumber = 1;
        var layout = new WorksheetGridLayout(sheet);
        for (int index = 0; index < ordered.Length; index++)
        {
            package.CheckCancellation();
            var item = ordered[index];
            if (item.Original is { } original)
            {
                package.Identity(PassthroughIdentity(sheetIndex, index), original.Id);
                root.Add(WritePreservedWorksheetObject(package, originals[original.Id], original, index, local, external));
            }
            else if (item.Chart is { } chart)
            {
                var projection = calculation.CalculateChart(sheet.Id, chart);
                string chartFile = $"chart{++nextChartId}.xml";
                string relation = $"rIdChart{index + 1}";
                string identity = ChartIdentity(sheetIndex, index);
                package.Identity(identity, chart.Id);
                for (int series = 0; series < chart.Series.Length; series++)
                    package.Identity(identity + ":series:" + series, chart.Series[series].Id);
                package.Add("xl/charts/" + chartFile, WriteWorksheetChart(projection, pivotCharts?.Chart(chart.Id)), ChartMime);
                local.Add((relation, "chart", "../charts/" + chartFile));
                root.Add(CreateWorksheetAnchor(chart.Anchor,
                    WriteWorksheetChartFrame(Allocate(chart.NativeNonvisualId), relation, chart.Formatting?.Description), chart.PrintWithSheet));
            }
            else if (item.Drawing is { } drawing)
            {
                package.Identity(DrawingIdentity(sheetIndex, index), drawing.Id);
                string? linkRelation = null, imageRelation = null;
                if (drawing.Hyperlink is { } url)
                {
                    linkRelation = $"rIdObjectLink{index + 1}";
                    external.Add((linkRelation, "hyperlink", url));
                }
                if (drawing.Picture is { } picture)
                {
                    imageRelation = $"rIdImage{index + 1}";
                    string file = package.Raster("xl/media", picture);
                    local.Add((imageRelation, "image", "../media/" + file));
                }
                var visual = WriteWorksheetObject(layout, drawing, Allocate(drawing.NativeNonvisualId), imageRelation, linkRelation);
                root.Add(CreateWorksheetAnchor(drawing.Anchor, visual, drawing.PrintWithSheet));
            }
        }
        foreach (var (slicer, view) in slicerViews)
            root.Add(CreateWorksheetAnchor(view.Anchor, WriteSlicerFrame(slicer, view, Allocate(0)), false));
        package.Add(path, root, DrawingMime);
        if (local.Count != 0 || external.Count != 0) package.Relationships(path, local, external);
        const string relationId = "rIdDrawing";
        sheetRelationships.Add((relationId, "drawing", $"../drawings/{filename}"));
        return new XElement(S + "drawing", new XAttribute(R + "id", relationId));

        uint Allocate(uint requested)
        {
            if (requested != 0 && claimed.Add(requested)) return requested;
            while (preferred.Contains(nextNumber) || !claimed.Add(nextNumber)) nextNumber++;
            return nextNumber++;
        }
    }

    private static WorksheetChartAnchor? NativeAnchor(XElement element) =>
        NativeAnchors(element).Select(node => TryReadChartAnchor(node, out var point) ? point : null)
            .FirstOrDefault(point => point is not null && WorkbookCharts.ValidAnchor(point));

    internal static IEnumerable<XElement> NativeAnchors(XElement element)
    {
        XNamespace mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
        if (element.Name != mc + "AlternateContent") return [element];
        return element.Elements(mc + "Choice").Concat(element.Elements(mc + "Fallback"))
            .SelectMany(branch => branch.Elements()).Where(item => item.Name.Namespace == WorksheetDrawing &&
                item.Name.LocalName is "oneCellAnchor" or "twoCellAnchor" or "absoluteAnchor");
    }

    private static XElement WritePreservedWorksheetObject(PackageWriter package, XElement element, WorksheetDrawingPassthrough native, int order,
        List<(string Id, string Type, string Target)> local, List<(string Id, string Type, string Target)> external)
    {
        string folder = $"xl/drawings/native/{native.Id:N}/";
        var paths = native.Parts.Select((part, index) => (part.Path, Target: folder + $"part{index + 1}" + Path.GetExtension(part.Path)))
            .ToDictionary(item => item.Path, item => item.Target, StringComparer.OrdinalIgnoreCase);
        string Target(WorksheetDrawingRelationship edge) => edge.External ? edge.Target : "/" + paths[edge.Target];
        foreach (var part in native.Parts)
        {
            string target = paths[part.Path];
            package.AddEmbeddedPart(target, part.Bytes.AsSpan(), part.ContentType);
            if (!part.Relationships.IsEmpty) package.Relationships(target,
                part.Relationships.Where(edge => !edge.External).Select(edge => (edge.Id, edge.Type, Target(edge))).ToArray(),
                part.Relationships.Where(edge => edge.External).Select(edge => (edge.Id, edge.Type, Target(edge))).ToArray());
        }
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var edge in native.Relationships)
        {
            string id = $"rIdNative{order + 1}_{ids.Count + 1}";
            ids.Add(edge.Id, id);
            (edge.External ? external : local).Add((id, edge.Type, Target(edge)));
        }
        foreach (var attribute in DrawingRelationshipAttributes(element))
            if (ids.TryGetValue(attribute.Value, out string? id)) attribute.Value = id;
        if (native.Anchor is { } anchor && NativeAnchor(element) is { } original && original != anchor)
        {
            foreach (var node in NativeAnchors(element).ToArray())
            {
                if (!TryReadChartAnchor(node, out _)) continue;
                var format = CreateWorksheetAnchor(anchor);
                node.Name = format.Name;
                node.Attribute("editAs")?.Remove();
                if (format.Attribute("editAs") is { } editAs) node.Add(new XAttribute(editAs));
                node.Elements().Where(child => child.Name.Namespace == WorksheetDrawing &&
                    child.Name.LocalName is "pos" or "from" or "to" or "ext").Remove();
                node.AddFirst(format.Elements());
            }
        }
        return element;
    }

    private static XElement WriteWorksheetObject(WorksheetGridLayout layout, DrawingObject item, uint id,
        string? imageRelation = null, string? linkRelation = null)
    {
        var props = new XElement(WorksheetDrawing + "cNvPr", new XAttribute("id", id), new XAttribute("name", item.Name),
            item.AlternateText is { } description ? new XAttribute("descr", description) : null);
        if (linkRelation is not null)
            props.Add(new XElement(A + "hlinkClick", new XAttribute(R + "id", linkRelation)));
        string preset = item.Kind switch
        {
            WorksheetDrawingKind.Ellipse => "ellipse", WorksheetDrawingKind.Line => "line", _ => "rect"
        };
        var bounds = layout.ChartBounds(item.Anchor);
        var shape = new XElement(WorksheetDrawing + "spPr",
            new XElement(A + "xfrm",
                item.Rotation == 0 ? null : new XAttribute("rot", (int)Math.Round(item.Rotation * 60_000)),
                item.FlipHorizontal ? new XAttribute("flipH", 1) : null,
                item.FlipVertical ? new XAttribute("flipV", 1) : null,
                new XElement(A + "off", new XAttribute("x", WorksheetGridLayout.Emus(bounds.X)), new XAttribute("y", WorksheetGridLayout.Emus(bounds.Y))),
                new XElement(A + "ext", new XAttribute("cx", WorksheetGridLayout.Emus(bounds.Width)),
                    new XAttribute("cy", WorksheetGridLayout.Emus(bounds.Height)))),
            new XElement(A + "prstGeom", new XAttribute("prst", preset), new XElement(A + "avLst")),
            ColorElement(item.Fill),
            new XElement(A + "ln", new XAttribute("w", WorksheetGridLayout.Emus(item.StrokeWidth)), ColorElement(item.Stroke)));
        if (imageRelation is not null)
            return new XElement(WorksheetDrawing + "pic",
                new XElement(WorksheetDrawing + "nvPicPr", props,
                    new XElement(WorksheetDrawing + "cNvPicPr", new XElement(A + "picLocks", new XAttribute("noChangeAspect", 1)))),
                new XElement(WorksheetDrawing + "blipFill", new XElement(A + "blip", new XAttribute(R + "embed", imageRelation)),
                    item.Crop is { } crop ? new XElement(A + "srcRect", CropPercent("l", crop.Left), CropPercent("t", crop.Top),
                        CropPercent("r", crop.Right), CropPercent("b", crop.Bottom)) : null,
                    new XElement(A + "stretch", new XElement(A + "fillRect"))), shape);
        if (item.Kind == WorksheetDrawingKind.Line)
            return new XElement(WorksheetDrawing + "cxnSp",
                new XElement(WorksheetDrawing + "nvCxnSpPr", props, new XElement(WorksheetDrawing + "cNvCxnSpPr")), shape);
        return new XElement(WorksheetDrawing + "sp",
            new XElement(WorksheetDrawing + "nvSpPr", props, new XElement(WorksheetDrawing + "cNvSpPr",
                item.Kind == WorksheetDrawingKind.TextBox ? new XAttribute("txBox", 1) : null)), shape,
            item.Text.Length == 0 ? null : new XElement(WorksheetDrawing + "txBody",
                new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
                item.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n').Select(line =>
                    new XElement(A + "p", new XElement(A + "r",
                        new XElement(A + "rPr", new XAttribute("sz", (int)Math.Round(item.FontSize * 75)), ColorElement(item.TextColor)),
                        new XElement(A + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), line))))));

        static XAttribute CropPercent(string name, double value) => new(name, (int)Math.Floor(value * 100_000));
        static XElement ColorElement(uint? value)
        {
            if (value is not { } color) return new XElement(A + "noFill");
            uint alpha = color >> 24;
            return new XElement(A + "solidFill", new XElement(A + "srgbClr",
                new XAttribute("val", (color & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture)),
                alpha == 255 ? null : new XElement(A + "alpha", new XAttribute("val", (int)Math.Round(alpha * 100_000d / 255)))));
        }
    }

    private static XElement CreateWorksheetAnchor(WorksheetChartAnchor anchor, XElement? visual = null, bool print = true)
    {
        string kind = anchor.Kind switch
        {
            WorksheetChartAnchorKind.Absolute => "absoluteAnchor",
            WorksheetChartAnchorKind.TwoCell => "twoCellAnchor",
            _ => "oneCellAnchor"
        };
        return new XElement(WorksheetDrawing + kind,
            anchor.To is null || anchor.Behavior == WorksheetChartAnchorBehavior.MoveAndResize ? null :
                new XAttribute("editAs", anchor.Behavior == WorksheetChartAnchorBehavior.Fixed ? "absolute" : "oneCell"),
            anchor.Absolute is { } position ? new XElement(WorksheetDrawing + "pos",
                new XAttribute("x", position.X), new XAttribute("y", position.Y)) : Marker("from", anchor.From),
            anchor.To is { } marker ? Marker("to", marker) :
                new XElement(WorksheetDrawing + "ext", new XAttribute("cx", anchor.Width), new XAttribute("cy", anchor.Height)),
            visual, visual is null ? null : new XElement(WorksheetDrawing + "clientData", print ? null : new XAttribute("fPrintsWithSheet", 0)));

        static XElement Marker(string name, WorksheetChartMarker marker) => new(WorksheetDrawing + name,
            new XElement(WorksheetDrawing + "col", marker.Cell.Column), new XElement(WorksheetDrawing + "colOff", marker.ColumnOffset),
            new XElement(WorksheetDrawing + "row", marker.Cell.Row), new XElement(WorksheetDrawing + "rowOff", marker.RowOffset));
    }
}
