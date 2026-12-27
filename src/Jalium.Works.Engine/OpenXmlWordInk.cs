using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace WordInkData = "urn:jalium-works:word-ink:1";
    private const int InkCoordinateSpace = 1_000_000;
    private const int InkSampleBytes = 32;

    // Store sample data separately from the accessible DrawingML outline. A change to the
    // outer transform is safe, but an externally reshaped contour must not revive stale samples.
    private static XElement WriteInkGeometry(TextFigureNode node)
    {
        var path = new XElement(A + "path", new XAttribute("w", InkCoordinateSpace), new XAttribute("h", InkCoordinateSpace),
            new XAttribute("stroke", "0"), new XAttribute("extrusionOk", "0"));
        var bounds = TextInk.OriginalBounds(node.Ink!, node.StrokeWidth);
        var outline = TextInk.Outline(node with { Frame = bounds });
        for (int i = 0; i < outline.Length; i++)
        {
            var p = outline[i];
            path.Add(new XElement(A + (i == 0 ? "moveTo" : "lnTo"), new XElement(A + "pt",
                new XAttribute("x", (int)Math.Round(p.X / bounds.Width * InkCoordinateSpace)),
                new XAttribute("y", (int)Math.Round(p.Y / bounds.Height * InkCoordinateSpace)))));
        }
        path.Add(new XElement(A + "close"));
        return new XElement(A + "custGeom", new XElement(A + "avLst"), new XElement(A + "gdLst"),
            new XElement(A + "ahLst"), new XElement(A + "cxnLst"),
            new XElement(A + "rect", new XAttribute("l", "l"), new XAttribute("t", "t"),
                new XAttribute("r", "r"), new XAttribute("b", "b")),
            new XElement(A + "pathLst", path));
    }

    private static XElement WriteInkExtension(TextFigureNode node)
    {
        var ink = node.Ink!;
        using var stream = new MemoryStream(ink.Points.Length * InkSampleBytes);
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var point in ink.Points)
            {
                writer.Write(point.X);
                writer.Write(point.Y);
                writer.Write(point.Pressure);
                writer.Write(point.TiltX);
                writer.Write(point.TiltY);
                writer.Write(point.Milliseconds);
            }
        }
        return new XElement(A + "extLst", new XElement(A + "ext", new XAttribute("uri", WordInkData.NamespaceName),
            new XElement(WordInkData + "trace", new XAttribute("width", node.StrokeWidth),
                ink.CommentThreadId is { } id ? new XAttribute("thread", id.ToString("N")) : null,
                Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length))));
    }

    private static TextFigureNode? ReadInkShape(XElement properties, TextFigureNode shape)
    {
        var extensions = properties.Element(A + "extLst")?.Elements(A + "ext")
            .Where(element => (string?)element.Attribute("uri") == WordInkData.NamespaceName).Take(2).ToArray();
        if (extensions is not { Length: > 0 }) return null;
        if (extensions.Length != 1 || extensions[0].Element(WordInkData + "trace") is not { } trace ||
            trace.HasElements || trace.Value.Length > TextInk.MaximumSamplesPerStroke * InkSampleBytes * 4 / 3 + 4 ||
            !double.TryParse((string?)trace.Attribute("width"), NumberStyles.Float, CultureInfo.InvariantCulture, out double width) ||
            HexColor(Attr(properties.Element(A + "solidFill")?.Element(A + "srgbClr"), "val")) is not { } color ||
            properties.Element(A + "ln")?.Element(A + "noFill") is null)
            throw InvalidInk();
        Guid? thread = null;
        if (trace.Attribute("thread") is { } reference)
        {
            if (!Guid.TryParseExact(reference.Value, "N", out var id) || id == Guid.Empty) throw InvalidInk();
            thread = id;
        }
        byte[] buffer;
        try { buffer = Convert.FromBase64String(trace.Value); }
        catch (FormatException) { throw InvalidInk(); }
        if (buffer.Length is 0 or > TextInk.MaximumSamplesPerStroke * InkSampleBytes || buffer.Length % InkSampleBytes != 0)
            throw InvalidInk();
        var samples = ImmutableArray.CreateBuilder<TextInkPoint>(buffer.Length / InkSampleBytes);
        using (var reader = new BinaryReader(new MemoryStream(buffer)))
        {
            while (samples.Count < samples.Capacity)
                samples.Add(new(reader.ReadDouble(), reader.ReadDouble(), reader.ReadSingle(), reader.ReadSingle(),
                    reader.ReadSingle(), reader.ReadInt32()));
        }
        var node = shape with { Stroke = color, StrokeWidth = width,
            Ink = new(samples.MoveToImmutable()) { CommentThreadId = thread } };
        var source = properties.Element(A + "custGeom")?.Element(A + "pathLst");
        var expected = WriteInkGeometry(node).Element(A + "pathLst")!;
        if (source is null || !Matches(source, expected))
            throw new InvalidDataException("墨迹轮廓已被外部修改，未套用旧笔迹。原始图形随源文件保留。");
        return node;

        static InvalidDataException InvalidInk() => new("墨迹数据无效或样式不受支持，原始图形随源文件保留。");

        static bool Matches(XElement source, XElement expected)
        {
            var actual = source.Elements().Take(2).ToArray();
            if (actual.Length != 1 || actual[0].Name != A + "path" ||
                (string?)actual[0].Attribute("w") != "1000000" || (string?)actual[0].Attribute("h") != "1000000") return false;
            using var parts = actual[0].Elements().GetEnumerator();
            foreach (var command in expected.Element(A + "path")!.Elements())
            {
                if (!parts.MoveNext() || parts.Current.Name != command.Name) return false;
                if (command.Element(A + "pt") is not { } point) continue;
                var p = parts.Current.Element(A + "pt");
                if (!Near(p, point, "x") || !Near(p, point, "y")) return false;
            }
            return !parts.MoveNext();
        }

        static bool Near(XElement? p, XElement q, string dimension) =>
            int.TryParse((string?)p?.Attribute(dimension), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) &&
            Math.Abs((long)n - (int)q.Attribute(dimension)!) <= 2;
    }
}
