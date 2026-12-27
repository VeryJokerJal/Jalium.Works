using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace WordShape = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    private static readonly XNamespace WordGroup = "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup";

    private static XElement? FigureChoice(XElement element)
    {
        if (element.Name != MarkupCompatibility + "AlternateContent") return null;
        foreach (var choice in element.Elements(MarkupCompatibility + "Choice"))
        {
            var draws = choice.Descendants().Where(item => item.Name.LocalName == "drawing").Take(2).ToArray();
            if (draws.Length == 1 && FigureContent(draws[0]) is not null &&
                choice.Elements().Count() == 1 && (choice.Elements().First() == draws[0] ||
                    choice.Elements().First() is { } run && run.Name.LocalName == "r" && run.Elements().All(item => item == draws[0] || item.Name.LocalName == "rPr")))
                return draws[0];
        }
        return null;
    }

    private static XElement? FigureContent(XElement drawing) => Child(Child(drawing.Elements().FirstOrDefault(), "graphic"), "graphicData")?
        .Elements().FirstOrDefault(item => item.Name == WordShape + "wsp" || item.Name == WordGroup + "wgp" || item.Name == ChartXml + "chart");

    private static string FigureKey(Guid paragraph, int index) => $"figure:{paragraph:N}:{index}";

    private sealed class WordFigureReader(PackageReader package, string part, XElement main, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly Dictionary<Guid, int> _sizes = [];
        private readonly HashSet<Guid> _ids = [];
        private readonly ImmutableArray<TextFigure>.Builder _figures = ImmutableArray.CreateBuilder<TextFigure>();
        private readonly XElement? _themeColors = package.Related(part, "theme") is { } themePath
            ? package.TryXml(themePath)?.Descendants(A + "clrScheme").FirstOrDefault() : null;
        private readonly ImmutableDictionary<Guid, OfficeChartPackageSource>.Builder _chartSources =
            ImmutableDictionary.CreateBuilder<Guid, OfficeChartPackageSource>();
        private HashSet<string>? _uniqueChartParts, _uniqueChartRelationships;
        private int _nodeCount, _chartCells, _inkSamples;

        internal ImmutableArray<TextFigure> Figures => _figures.ToImmutable();
        internal ImmutableDictionary<Guid, OfficeChartPackageSource> ChartSources => _chartSources.ToImmutable();

        internal bool Read(XElement drawing, Guid paragraph)
        {
            if (FigureContent(drawing) is not { } contents) return false;
            bool isChart = contents.Name == ChartXml + "chart";
            var frame = Child(drawing, "anchor") ?? (isChart ? Child(drawing, "inline") : null);
            bool approximate = false;
            var placement = frame is null ? null : frame.Name.LocalName == "inline"
                ? new TextPictureAnchor(TextPictureHorizontalReference.Margin, TextPictureVerticalReference.Paragraph,
                    Wrap: TextPictureWrap.TopAndBottom, AllowOverlap: false)
                : ReadWordPictureAnchor(frame, out approximate);
            if (frame is null || placement is null ||
                placement.Horizontal == TextPictureHorizontalReference.Character || placement.Vertical == TextPictureVerticalReference.Line ||
                placement.Vertical == TextPictureVerticalReference.Paragraph && placement.VerticalAlignment is TextPictureAlignment.Center or TextPictureAlignment.End)
            {
                figuresLoss("行内形状或字符、行相对定位的图形随源文件保留。");
                return true;
            }
            try
            {
                if (approximate) figuresLoss("部分图形环绕或锚点细节以近似方式显示。");
                int index = _sizes.GetValueOrDefault(paragraph);
                string key = FigureKey(paragraph, index);
                int available = TextFigures.MaximumNodes - _nodeCount;
                OfficeChartPackageSource? chartSource = null;
                var root = isChart ? ReadChart(contents, frame, key, paragraph, out chartSource) :
                    ReadNode(contents, key, depth: 0, ref available, Child(frame, "docPr"), Child(frame, "extent"));
                var newIds = new HashSet<Guid>();
                int count = 0;
                TextFigures.ValidateNode(root, newIds, 0, ref count);
                if (newIds.Any(_ids.Contains)) throw new InvalidDataException("重复的原生图形标识。");
                int chartCells = root.Chart is { } chart ? chart.Categories.Length * chart.Series.Length : 0;
                int samples = root.Ink?.Points.Length ?? 0;
                if (_nodeCount + count > TextFigures.MaximumNodes || _chartCells + chartCells > SlideChart.MaximumDocumentCells ||
                    _inkSamples + samples > TextInk.MaximumDocumentSamples)
                    throw new InvalidDataException("图表或图形超出可编辑容量。");
                _ids.UnionWith(newIds);
                _nodeCount += count;
                _chartCells += chartCells;
                _inkSamples += samples;
                _figures.Add(new(paragraph, placement, root));
                if (chartSource is not null) _chartSources.Add(root.Id, chartSource);
                _sizes[paragraph] = index + 1;
            }
            catch (InvalidDataException error) { figuresLoss(error.Message); }
            return true;
        }

        private TextFigureNode ReadChart(XElement contents, XElement frame, string key, Guid paragraph, out OfficeChartPackageSource? chartSource)
        {
            Guid id = package.Identity(key);
            var target = new CompatibilityTarget(paragraph, id);
            OfficeChartPackageSource? candidate = null;
            if (ReadEmbeddedOfficeChart(package, part, contents, key, "DOC", notices, out bool unavailable,
                    target, editable => candidate = editable) is not { } chart)
                throw new InvalidDataException("该图表缺少可读取的数据或使用暂未支持的图表类型，原始对象随源文件保留。");
            chartSource = candidate is not null && HasUniqueChartReference(contents, candidate.Part) ? candidate : null;
            if (frame.Name.LocalName == "inline")
                notices.Add(Loss("DOC-CHART-INLINE", part, "行内图表以段落中的上下环绕对象显示。") with { Targets = [target] });
            bool cacheOnly = unavailable && chart.WorkbookLink is null;
            if (cacheOnly)
                notices.Add(Loss("DOC-CHART-SOURCE", part, "图表使用文件内缓存。可选择工作簿重新链接，也可保存为独立的可编辑副本。")
                    with { Targets = [target] });
            var extent = Child(frame, "extent");
            var properties = Child(frame, "docPr");
            return new TextFigureNode(id, TextFigureKind.Chart,
                new(0, 0, Point(extent, "cx"), Point(extent, "cy")), Attr(properties, "name") ?? chart.Title)
            { Chart = chart, ChartSourceUnavailable = cacheOnly, AlternateText = ReadFigureDescription(properties) };
        }

        private bool HasUniqueChartReference(XElement chart, string chartPart)
        {
            _uniqueChartParts ??= package.UniqueRelatedParts("chart");
            _uniqueChartRelationships ??= main.Descendants(ChartXml + "chart").Select(RelationshipId).OfType<string>()
                .GroupBy(id => id, StringComparer.Ordinal).Where(group => group.Count() == 1)
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            return RelationshipId(chart) is { } id && _uniqueChartParts.Contains(chartPart) && _uniqueChartRelationships.Contains(id);
        }

        private TextFigureNode ReadNode(XElement source, string key, int depth, ref int available,
            XElement? rootLabel = null, XElement? outerSize = null)
        {
            package.CheckCancellation();
            if (depth > TextFigures.MaximumDepth || --available < 0) throw new InvalidDataException("图形组合超出容量。");
            bool group = source.Name == WordGroup + "wgp" || source.Name == WordGroup + "grpSp";
            var properties = Child(source, group ? "grpSpPr" : "spPr") ?? throw new InvalidDataException("图形缺少几何属性。");
            var transform = Child(properties, "xfrm");
            var offset = Child(transform, "off");
            var extent = Child(transform, "ext") ?? outerSize;
            var frame = new LogicalBounds(depth == 0 ? 0 : Point(offset, "x", 0), depth == 0 ? 0 : Point(offset, "y", 0),
                Point(extent, "cx"), Point(extent, "cy"));
            double rotation = Number(Attr(transform, "rot"), 0) / 60_000d;
            bool flipX = FigureFlag(transform, "flipH"), flipY = FigureFlag(transform, "flipV");
            var label = rootLabel ?? Child(source, "cNvPr");
            string name = Attr(label, "name") ?? "";
            var id = package.Identity(key);
            if (group)
            {
                var children = ImmutableArray.CreateBuilder<TextFigureNode>();
                if (properties.Elements().Any(item => item.Name != A + "xfrm")) figuresLoss("部分组合效果以基础几何显示。");
                foreach (var child in source.Elements().Where(item => item.Name.LocalName is not ("cNvPr" or "cNvGrpSpPr" or "grpSpPr")))
                {
                    if (child.Name != WordShape + "wsp" && child.Name != WordGroup + "grpSp")
                        throw new InvalidDataException("组合内的嵌入图片、图表或其他未知图形随源文件保留。");
                    children.Add(ReadNode(child, key + ":" + children.Count, depth + 1, ref available));
                }
                var childOffset = Child(transform, "chOff");
                var childExtent = Child(transform, "chExt");
                return new(id, TextFigureKind.Group, frame, name, rotation, flipX, flipY)
                {
                    AlternateText = ReadFigureDescription(label),
                    ChildSpace = new(Point(childOffset, "x", 0), Point(childOffset, "y", 0),
                        Point(childExtent, "cx", frame.Width), Point(childExtent, "cy", frame.Height)),
                    Children = children.ToImmutable()
                };
            }

            if (depth == 0 && Child(source, "linkedTxbx") is null && Child(source, "txbx") is null &&
                Child(properties, "custGeom") is not null &&
                ReadInkShape(properties, new TextFigureNode(id, TextFigureKind.Ink, frame, name, rotation, flipX, flipY)
                    { AlternateText = ReadFigureDescription(label) }) is { } ink) return ink;
            if (Child(source, "linkedTxbx") is not null || Child(properties, "custGeom") is not null)
                throw new InvalidDataException("自定义路径或链接文本框随源文件保留。");
            var drawingText = Child(Child(source, "txbx"), "txbxContent");
            var body = Child(source, "bodyPr");
            string? warp = Attr(Child(body, "prstTxWarp"), "prst");
            if (warp is not (null or "textNoShape")) figuresLoss("艺术字变形使用直排文字显示。");
            string? preset = Attr(Child(properties, "prstGeom"), "prst");
            var kind = preset switch
            {
                "line" or "straightConnector1" => TextFigureKind.Connector,
                "ellipse" => TextFigureKind.Ellipse,
                "rect" or null when FigureFlag(body, "fromWordArt") || warp is not null => TextFigureKind.WordArt,
                "rect" or null when FigureFlag(Child(source, "cNvSpPr"), "txBox") => TextFigureKind.TextBox,
                "rect" or null => TextFigureKind.Rectangle,
                _ => throw new InvalidDataException("此预设形状随源文件保留。")
            };
            if (Child(source, "cNvCnPr")?.Elements().Any(item => item.Name.LocalName is "stCxn" or "endCxn") == true)
                figuresLoss("原生连接关系随源文件保留，连接线以当前端点呈现。");
            var line = Child(properties, "ln");
            var style = Child(source, "style");
            string? fill = kind == TextFigureKind.Connector ? null : ReadPaint(properties, Child(style, "fillRef"));
            string? stroke = ReadPaint(line, Child(style, "lnRef"));
            if (kind == TextFigureKind.Connector && stroke is null) stroke = "#1D2C25";
            if (properties.Elements().Any(item => item.Name.LocalName is not ("xfrm" or "prstGeom" or "solidFill" or "noFill" or "ln")) ||
                line?.Elements().Any(item => item.Name.LocalName is not ("solidFill" or "noFill")) == true)
                figuresLoss("渐变、虚线、箭头和其他形状效果以基础几何显示。");
            var (text, color, size, alignment) = ReadFigureText(drawingText);
            if (body?.Attributes().Any(attr => !attr.IsNamespaceDeclaration && attr.Name.LocalName is not ("fromWordArt" or "wrap")) == true)
                figuresLoss("文本框的高级内边距和文字方向随源文件保留。");
            return new(id, kind, frame, name, rotation, flipX, flipY, fill, stroke,
                Point(line, "w", 1), text, color, size, alignment) { AlternateText = ReadFigureDescription(label) };
        }

        private (string Text, string Color, double Size, ParagraphAlignment Alignment) ReadFigureText(XElement? item)
        {
            var lines = Items(item, "p").ToArray();
            var runs = lines.SelectMany(line => Items(line, "r")).ToArray();
            var first = Child(runs.FirstOrDefault(), "rPr");
            string color = HexColor(Attr(Child(first, "color"), "val")) ?? "#1D2C25";
            double size = Number(Attr(Child(first, "sz"), "val"), 32) / 2;
            string? alignment = Align(lines.FirstOrDefault());
            if (item?.Elements().Any(child => child.Name.LocalName != "p") == true ||
                lines.Any(line => Align(line) != alignment || line.Elements().Any(child => child.Name.LocalName is not ("pPr" or "r"))) ||
                runs.Any(run => !XNode.DeepEquals(Child(run, "rPr"), first) || run.Elements().Any(child => child.Name.LocalName is not ("rPr" or "t" or "br" or "cr" or "tab"))) ||
                first?.Elements().Any(child => child.Name.LocalName is not ("color" or "sz")) == true)
                figuresLoss("图形内的富文本样式使用统一格式显示。");
            return (string.Join('\n', lines.Select(line => string.Concat(Items(line, "r").SelectMany(run => run.Elements()
                .Select(child => child.Name.LocalName switch { "t" => child.Value, "br" or "cr" => "\n", "tab" => "\t", _ => "" }))))), color, size,
                alignment switch { "right" => ParagraphAlignment.Right, "center" => ParagraphAlignment.Center, "both" => ParagraphAlignment.Justify, _ => ParagraphAlignment.Left });

            static string? Align(XElement? paragraph) => Attr(Child(Child(paragraph, "pPr"), "jc"), "val");
        }

        private string? ReadPaint(XElement? properties, XElement? fallback)
        {
            if (Child(properties, "noFill") is not null) return null;
            var solid = Child(properties, "solidFill") ?? fallback;
            var rgb = Child(solid, "srgbClr");
            var scheme = Child(solid, "schemeClr");
            if (rgb?.HasElements == true || scheme?.HasElements == true) figuresLoss("部分主题颜色变换以基础颜色显示。");
            if (rgb is not null) return HexColor(Attr(rgb, "val"));
            return Attr(scheme, "val") is { } key ?
                HexColor(Attr(Child(Child(_themeColors, key), "srgbClr"), "val") ?? Attr(Child(Child(_themeColors, key), "sysClr"), "lastClr")) ??
                (key is "lt1" or "bg1" ? "#FFFFFF" : key is "dk1" or "tx1" ? "#000000" : "#4472C4") : null;
        }

        private void figuresLoss(string message) => notices.Add(Loss("DOC-FIGURE", part, message));
    }

    private sealed class WordFigureWriter(Action<string, Guid> identify, Func<int, Guid, SlideChart, string> addChart,
        Func<int>? allocateNativeId = null)
    {
        private readonly Dictionary<Guid, int> _sizes = [];
        private int _docId = 500_000, _childId = 510_000;

        internal WordFigureWriter(PackageWriter package, List<(string Id, string Type, string Target)> relationships)
            : this(package.Identity, (drawingId, id, chart) =>
            {
                string filename = WriteEmbeddedOfficeChart(package, "word", $"chart{drawingId}", id, chart);
                string link = $"rIdWordChart{drawingId}";
                relationships.Add((link, "chart", "charts/" + filename));
                return link;
            }) { }

        internal XElement Write(TextFigure figure)
        {
            int index = _sizes.GetValueOrDefault(figure.AnchorParagraphId);
            _sizes[figure.AnchorParagraphId] = index + 1;
            return WriteAt(figure, index);
        }

        internal XElement WriteAt(TextFigure figure, int index)
        {
            var model = figure.Root;
            string key = FigureKey(figure.AnchorParagraphId, index);
            int drawingId = allocateNativeId?.Invoke() ?? ++_docId;
            XNamespace native = model.Kind switch { TextFigureKind.Group => WordGroup, TextFigureKind.Chart => ChartXml, _ => WordShape };
            var extent = new XElement(WordDrawing + "extent", Dimensions(model.Frame));
            var data = new XElement(A + "graphicData", new XAttribute("uri", native.NamespaceName),
                model.Chart is { } chart ? WriteChart(key, drawingId, model.Id, chart) : WriteNode(model, key));
            var anchor = WriteWordPictureAnchor(figure.Anchor, extent, [
                DrawingProperties(WordDrawing + "docPr", drawingId, model.Name, model.AlternateText),
                new XElement(A + "graphic", data)]);
            return new XElement(W + "r", new XElement(W + "drawing", anchor));
        }

        private XElement WriteChart(string key, int drawingId, Guid id, SlideChart chart)
        {
            identify(key, id);
            return new XElement(ChartXml + "chart", new XAttribute(R + "id", addChart(drawingId, id, chart)));
        }

        private XElement WriteNode(TextFigureNode node, string key, bool nested = false)
        {
            identify(key, node.Id);
            var transform = new XElement(A + "xfrm",
                node.Rotation % 360 != 0 ? new XAttribute("rot", (int)Math.Round(node.Rotation % 360 * 60_000)) : null,
                node.FlipX ? new XAttribute("flipH", 1) : null, node.FlipY ? new XAttribute("flipV", 1) : null,
                new XElement(A + "off", Coordinates(node.Frame)), new XElement(A + "ext", Dimensions(node.Frame)));
            if (node.Kind == TextFigureKind.Group)
            {
                var space = node.ChildSpace!;
                transform.Add(new XElement(A + "chOff", Coordinates(space)), new XElement(A + "chExt", Dimensions(space)));
                return new XElement(WordGroup + (nested ? "grpSp" : "wgp"),
                    nested ? DrawingProperties(WordGroup + "cNvPr", NextChildId(), node.Name, node.AlternateText) : null,
                    new XElement(WordGroup + "cNvGrpSpPr"), new XElement(WordGroup + "grpSpPr", transform),
                    node.Children.Select((child, index) => WriteNode(child, key + ":" + index, nested: true)));
            }

            if (node.Ink is not null)
                return new XElement(WordShape + "wsp", new XElement(WordShape + "cNvSpPr"),
                    new XElement(WordShape + "spPr", transform, WriteInkGeometry(node), Paint(node.Stroke),
                        new XElement(A + "ln", new XElement(A + "noFill")), WriteInkExtension(node)),
                    new XElement(WordShape + "bodyPr"));

            string preset = node.Kind switch { TextFigureKind.Ellipse => "ellipse", TextFigureKind.Connector => "line", _ => "rect" };
            bool textbox = node.Kind is TextFigureKind.TextBox or TextFigureKind.WordArt;
            return new XElement(WordShape + "wsp",
                nested ? DrawingProperties(WordShape + "cNvPr", NextChildId(), node.Name, node.AlternateText) : null,
                node.Kind == TextFigureKind.Connector ? new XElement(WordShape + "cNvCnPr") :
                    new XElement(WordShape + "cNvSpPr", textbox ? new XAttribute("txBox", 1) : null),
                new XElement(WordShape + "spPr", transform, new XElement(A + "prstGeom", new XAttribute("prst", preset), new XElement(A + "avLst")),
                    Paint(node.Fill), new XElement(A + "ln", new XAttribute("w", Emu(node.StrokeWidth)), Paint(node.Stroke))),
                node.Text.Length == 0 && !textbox ? null : new XElement(WordShape + "txbx", new XElement(W + "txbxContent", WriteFigureText(node))),
                new XElement(WordShape + "bodyPr", node.Kind == TextFigureKind.WordArt ? new XAttribute("fromWordArt", 1) : null,
                    node.Kind == TextFigureKind.WordArt ? new XElement(A + "prstTxWarp", new XAttribute("prst", "textNoShape"), new XElement(A + "avLst")) : null));
        }

        private int NextChildId() => allocateNativeId?.Invoke() ?? ++_childId;

        private static IEnumerable<XElement> WriteFigureText(TextFigureNode node)
        {
            string alignment = node.TextAlignment switch
            {
                ParagraphAlignment.Center => "center", ParagraphAlignment.Right => "right", ParagraphAlignment.Justify => "both", _ => "left"
            };
            foreach (string line in node.Text.ReplaceLineEndings("\n").Split('\n'))
                yield return new XElement(W + "p", new XElement(W + "pPr", new XElement(W + "jc", new XAttribute(W + "val", alignment))),
                    WriteRun(new TextRun(line, new TextFormat(PointSize: node.TextSize, Color: node.TextColor))));
        }

        private static XElement Paint(string? color) => color is null ? new XElement(A + "noFill") :
            new XElement(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", ColorValue(color))));

        private static XElement DrawingProperties(XName tag, int id, string name, string? description = null) =>
            new(tag, new XAttribute("id", id), new XAttribute("name", name),
                string.IsNullOrEmpty(description) ? null : new XAttribute("descr", description));
        private static XAttribute[] Coordinates(LogicalBounds frame) => [new("x", Emu(frame.X)), new("y", Emu(frame.Y))];
        private static XAttribute[] Dimensions(LogicalBounds frame) => [new("cx", Emu(frame.Width)), new("cy", Emu(frame.Height))];
    }

    private static string? ReadFigureDescription(XElement? properties)
    {
        const int maximumLength = 2048;
        string? description = Attr(properties, "descr");
        return description is { Length: > maximumLength }
            ? description[..(char.IsHighSurrogate(description[maximumLength - 1]) ? maximumLength - 1 : maximumLength)]
            : description;
    }

    private static double Point(XElement? element, string attribute, double fallback = double.NaN) =>
        Number(Attr(element, attribute), fallback * EmuPerPoint) / EmuPerPoint;

    private static bool FigureFlag(XElement? element, string attribute) => Attr(element, attribute) is "1" or "true" or "on";
}
