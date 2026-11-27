using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal enum SlideSvgLineCap { Butt, Round, Square }
internal enum SlideSvgLineJoin { Miter, Round, Bevel }
internal sealed record SlideSvgStroke(uint Argb, float Width, SlideSvgLineCap Cap, SlideSvgLineJoin Join, float Miter);
internal sealed record SlideSvgPath(string Data, Matrix3x2 Transform, uint? Fill, SlideSvgStroke? Stroke, bool EvenOdd);

/// <summary>Reads a bounded, passive SVG into paths shared by the stage and fixed output.</summary>
internal sealed record SlideSvgDrawing(LogicalBounds ViewBox, double Width, double Height, string Alignment, bool Slice,
    ImmutableArray<SlideSvgPath> Paths, bool Limited)
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private const string PathAlphabet = "0123456789.,-+eE MmLlHhVvCcSsQqTtAaZz\r\n\t";
    private static readonly HashSet<string> StyleNames = new(StringComparer.Ordinal)
    {
        "fill", "fill-rule", "fill-opacity", "stroke", "stroke-width", "stroke-linecap", "stroke-linejoin", "stroke-miterlimit",
        "stroke-opacity", "color", "opacity", "display", "visibility"
    };
    private static readonly HashSet<string> GeometryLengths = new(StringComparer.Ordinal)
    {
        "x", "y", "width", "height", "x1", "y1", "x2", "y2", "r", "rx", "ry", "cx", "cy"
    };

    internal static SlideSvgDrawing Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > SlideVisualAsset.MaximumSvgBytes) throw new InvalidDataException("SVG 超出文件预算。");
        XElement root;
        try
        {
            using var source = new MemoryStream(bytes.ToArray(), writable: false);
            using var reader = XmlReader.Create(source, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = SlideVisualAsset.MaximumSvgBytes * 2
            });
            int nodes = 0;
            while (reader.Read())
            {
                if (reader.Depth > 28 || ++nodes > 12_000 || reader.NodeType == XmlNodeType.ProcessingInstruction)
                    throw new InvalidDataException("SVG 超出结构预算或包含处理指令。");
            }
            source.Position = 0;
            using var treeReader = XmlReader.Create(source, reader.Settings);
            root = XElement.Load(treeReader);
        }
        catch (XmlException error) { throw new InvalidDataException("SVG XML 无效。", error); }
        if (root.Name != Svg + "svg") throw new InvalidDataException("需要有效的 SVG 文档。");

        foreach (var element in root.DescendantsAndSelf())
        {
            if (element.Name.LocalName is "script" or "foreignObject" or "iframe" or "object" or "embed" or
                "animate" or "animateMotion" or "animateTransform" or "set" or "discard" ||
                element.Name.LocalName == "style" && (element.HasElements || !SafeCss(element.Value)))
                throw new InvalidDataException("SVG 包含活动内容，无法作为安全的嵌入图形打开。");
            foreach (var attribute in element.Attributes().Where(item => !item.IsNamespaceDeclaration))
            {
                string name = attribute.Name.LocalName;
                string value = attribute.Value;
                if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase) || attribute.Name == XNamespace.Xml + "base" ||
                    name.Equals("href", StringComparison.OrdinalIgnoreCase) && !LocalReference(value) ||
                    name is "src" or "data" or "poster" || !SafeUrlFunctions(value) ||
                    name == "style" && !SafeCss(value))
                    throw new InvalidDataException("SVG 包含事件处理或对外部资源的引用。");
            }
        }

        bool limited = root.Descendants(Svg + "style").Any();
        var view = Attribute(root, "viewBox") is { } viewBox ? Numbers(viewBox) : [];
        string? rootWidth = Attribute(root, "width"), rootHeight = Attribute(root, "height");
        limited |= RelativeLength(rootWidth, permitPercentage: true) || RelativeLength(rootHeight, permitPercentage: true);
        double width = Dimension(RelativeLength(rootWidth, permitPercentage: true) ? null : rootWidth, view.Count == 4 ? view[2] : 300);
        double height = Dimension(RelativeLength(rootHeight, permitPercentage: true) ? null : rootHeight, view.Count == 4 ? view[3] : 150);
        var box = view.Count == 4 ? new LogicalBounds(view[0], view[1], view[2], view[3]) : new(0, 0, width, height);
        if (view.Count is not (0 or 4) || width < .0001 || height < .0001 || box.Width < .0001 || box.Height < .0001)
            throw new InvalidDataException("SVG 的视口尺寸无效。");
        var aspect = (Attribute(root, "preserveAspectRatio") ?? "xMidYMid meet").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var alignment = aspect.FirstOrDefault() ?? "xMidYMid";
        if (alignment is not ("none" or "xMinYMin" or "xMidYMin" or "xMaxYMin" or "xMinYMid" or "xMidYMid" or "xMaxYMid" or
            "xMinYMax" or "xMidYMax" or "xMaxYMax") || aspect.Length > 2 || aspect.Length == 2 && aspect[1] is not ("meet" or "slice"))
            limited = true;
        var paths = ImmutableArray.CreateBuilder<SlideSvgPath>();
        Walk(root, new(), Matrix3x2.Identity);
        return new(box, width, height, limited ? "xMidYMid" : alignment, aspect.Length == 2 && aspect[1] == "slice",
            paths.ToImmutable(), limited);

        void Walk(XElement node, SvgStyle inherited, Matrix3x2 parent)
        {
            if (node.Name.Namespace != Svg) { limited = true; return; }
            string kind = node.Name.LocalName;
            if (kind is "title" or "desc" or "metadata" or "defs" or "style") return;
            var declarations = node.Attributes().Where(attr => attr.Name.Namespace == XNamespace.None && StyleNames.Contains(attr.Name.LocalName))
                .ToDictionary(attr => attr.Name.LocalName, attr => attr.Value, StringComparer.Ordinal);
            if (Attribute(node, "style") is { } inline)
                foreach (string declaration in inline.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var pair = declaration.Split(':', 2, StringSplitOptions.TrimEntries);
                    if (pair.Length != 2 || !StyleNames.Contains(pair[0])) limited = true;
                    else declarations[pair[0]] = pair[1];
                }
            string? Get(string key) => declarations.GetValueOrDefault(key);
            if (Get("display") == "none") return;
            if (RelativeLength(Get("stroke-width"), permitPercentage: false) ||
                !ReferenceEquals(node, root) && node.Attributes().Any(attr => GeometryLengths.Contains(attr.Name.LocalName) &&
                    RelativeLength(attr.Value, permitPercentage: false)))
            { limited = true; return; }
            if (node.Attributes().Any(attr => attr.Name.LocalName is "clip-path" or "mask" or "filter" or "stroke-dasharray" or
                "stroke-dashoffset" or "paint-order" or "marker-start" or "marker-mid" or "marker-end" or "vector-effect")) limited = true;
            string color = Get("color") ?? inherited.Color;
            var appearance = inherited with
            {
                Color = color, Fill = Get("fill") ?? inherited.Fill, Stroke = Get("stroke") ?? inherited.Stroke,
                FillOpacity = Opacity(Get("fill-opacity"), inherited.FillOpacity), StrokeOpacity = Opacity(Get("stroke-opacity"), inherited.StrokeOpacity),
                Width = (float)Dimension(Get("stroke-width"), inherited.Width), Cap = Get("stroke-linecap") ?? inherited.Cap,
                Join = Get("stroke-linejoin") ?? inherited.Join, Miter = (float)Dimension(Get("stroke-miterlimit"), inherited.Miter),
                EvenOdd = Get("fill-rule") is { } rule ? rule == "evenodd" : inherited.EvenOdd,
                Visible = Get("visibility") is { } visibility ? visibility == "visible" : inherited.Visible
            };
            float opacity = Opacity(Get("opacity"), 1);
            var transform = (Attribute(node, "transform") is { } transformText ? Transform(transformText) : Matrix3x2.Identity) * parent;
            if (!Bounded(transform)) throw new InvalidDataException("SVG 变换超出坐标范围。");
            if (kind == "g" || ReferenceEquals(node, root))
            {
                limited |= opacity < 1;
                foreach (var child in node.Elements()) Walk(child, appearance, transform);
                return;
            }
            if (!appearance.Visible) return;
            string? path = kind switch
            {
                "path" => Attribute(node, "d") ?? "", "rect" => Rectangle(node), "circle" or "ellipse" => Ellipse(node),
                "line" => FormattableString.Invariant($"M{GetNumber(node, "x1")} {GetNumber(node, "y1")} L{GetNumber(node, "x2")} {GetNumber(node, "y2")}"),
                "polyline" or "polygon" => Polygon(node, kind == "polygon"), _ => null
            };
            if (path is null) { limited = true; return; }
            if (path.Length == 0) return;
            if (path.Length > 48_000 || path.Any(ch => !PathAlphabet.Contains(ch)))
                throw new InvalidDataException("SVG 路径超出长度或包含无效指令。");
            ValidatePathNumbers(path);
            var fill = TryColor(appearance.Fill, color, opacity * appearance.FillOpacity);
            var line = TryColor(appearance.Stroke, color, opacity * appearance.StrokeOpacity);
            if (appearance.Cap is not ("butt" or "round" or "square") || appearance.Join is not ("miter" or "round" or "bevel") ||
                Get("fill-rule") is not (null or "nonzero" or "evenodd") || appearance.Miter < 1 || appearance.Width < 0 ||
                opacity < 1 && fill is not null && line is not null) limited = true;
            var stroke = line is { } ink && appearance.Width > 0 ? new SlideSvgStroke(ink, appearance.Width,
                appearance.Cap switch { "round" => SlideSvgLineCap.Round, "square" => SlideSvgLineCap.Square, _ => SlideSvgLineCap.Butt },
                appearance.Join switch { "round" => SlideSvgLineJoin.Round, "bevel" => SlideSvgLineJoin.Bevel, _ => SlideSvgLineJoin.Miter }, appearance.Miter) : null;
            if (fill is not null || stroke is not null) paths.Add(new(path, transform, fill, stroke, appearance.EvenOdd));
        }

        uint? TryColor(string source, string color, float alpha)
        {
            string value = source.Trim();
            if (value == "currentColor") value = color;
            if (value is "none" or "transparent") return null;
            if (Color(value) is not { } ink) { limited = true; return null; }
            return ink & 0x00FFFFFF | (uint)Math.Round((ink >> 24) * alpha) << 24;
        }
    }

    internal Matrix3x2 Project(LogicalBounds frame, ImageCrop? crop)
    {
        double w = frame.Width / (1 - (crop?.Left ?? 0) - (crop?.Right ?? 0));
        double h = frame.Height / (1 - (crop?.Top ?? 0) - (crop?.Bottom ?? 0));
        double x = frame.X - w * (crop?.Left ?? 0), y = frame.Y - h * (crop?.Top ?? 0);
        double sx = Width / ViewBox.Width, sy = Height / ViewBox.Height, dx = 0, dy = 0;
        if (Alignment != "none")
        {
            sx = sy = Slice ? Math.Max(sx, sy) : Math.Min(sx, sy);
            dx = (Width - ViewBox.Width * sx) * (Alignment.StartsWith("xMax", StringComparison.Ordinal) ? 1 : Alignment.StartsWith("xMid", StringComparison.Ordinal) ? .5 : 0);
            dy = (Height - ViewBox.Height * sy) * (Alignment.EndsWith("Max", StringComparison.Ordinal) ? 1 : Alignment.EndsWith("Mid", StringComparison.Ordinal) ? .5 : 0);
        }
        return new((float)(sx * w / Width), 0, 0, (float)(sy * h / Height),
            (float)(x + (dx - ViewBox.X * sx) * w / Width), (float)(y + (dy - ViewBox.Y * sy) * h / Height));
    }

    internal static bool LocalReference(string value) => value.Length is > 1 and <= 257 && value[0] == '#' &&
        value.AsSpan(1).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-.:".AsSpan()) < 0;

    private static bool SafeUrlFunctions(string source)
    {
        int start = 0;
        while ((start = source.IndexOf("url(", start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = source.IndexOf(')', start + 4);
            if (end < 0 || !LocalReference(source[(start + 4)..end].Trim().Trim('"', '\''))) return false;
            start = end + 1;
        }
        return true;
    }

    private static bool SafeCss(string input) => input.IndexOfAny(['\\', '@']) < 0 &&
        !input.Contains("/*", StringComparison.Ordinal) && !input.Contains("expression", StringComparison.OrdinalIgnoreCase) &&
        !input.Contains("behavior", StringComparison.OrdinalIgnoreCase) && !input.Contains("-moz-binding", StringComparison.OrdinalIgnoreCase) &&
        SafeUrlFunctions(input);

    private static string? Attribute(XElement node, string name) => (string?)node.Attribute(name);
    private static double GetNumber(XElement node, string name, double fallback = 0) => Dimension(Attribute(node, name), fallback);

    private static bool RelativeLength(string? text, bool permitPercentage)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string value = text.Trim();
        if (value.EndsWith('%')) return !permitPercentage;
        if (value.EndsWith(')')) return true;
        return char.IsAsciiLetter(value[^1]) && !(value.EndsWith("px", StringComparison.Ordinal) || value.EndsWith("pt", StringComparison.Ordinal) ||
            value.EndsWith("pc", StringComparison.Ordinal) || value.EndsWith("mm", StringComparison.Ordinal) || value.EndsWith("cm", StringComparison.Ordinal) ||
            value.EndsWith("in", StringComparison.Ordinal));
    }

    private static double Dimension(string? text, double fallback)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().EndsWith('%')) return fallback;
        var input = text.Trim();
        foreach (var (suffix, factor) in new (string, double)[] { ("px", 1), ("pt", 96.0 / 72), ("pc", 16), ("mm", 96.0 / 25.4),
            ("cm", 96.0 / 2.54), ("in", 96) })
            if (input.EndsWith(suffix, StringComparison.Ordinal)) return Number(input.AsSpan()[..^suffix.Length]) * factor;
        return Number(input);
    }

    private static double Number(ReadOnlySpan<char> token) => double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
        double.IsFinite(value) && Math.Abs(value) <= 1_000_000 ? value : throw new InvalidDataException("SVG 长度或坐标无效。");

    private static void ValidatePathNumbers(string data)
    {
        int index = 0;
        while (index < data.Length)
        {
            char ch = data[index];
            if (!char.IsAsciiDigit(ch) && ch is not ('.' or '+' or '-')) { index++; continue; }
            int start = index++;
            while (index < data.Length && char.IsAsciiDigit(data[index])) index++;
            if (ch != '.' && index < data.Length && data[index] == '.')
            {
                index++;
                while (index < data.Length && char.IsAsciiDigit(data[index])) index++;
            }
            if (index < data.Length && data[index] is 'e' or 'E')
            {
                index++;
                if (index < data.Length && data[index] is '+' or '-') index++;
                while (index < data.Length && char.IsAsciiDigit(data[index])) index++;
            }
            _ = Number(data.AsSpan(start, index - start));
        }
    }

    private static float Opacity(string? text, float fallback) => text is null ? fallback : text.Trim().EndsWith('%')
        ? (float)Math.Clamp(Number(text.AsSpan().Trim()[..^1]) / 100, 0, 1) : (float)Math.Clamp(Number(text), 0, 1);

    private static List<double> Numbers(string source)
    {
        var values = new List<double>();
        int cursor = 0;
        while (cursor < source.Length)
        {
            if (char.IsWhiteSpace(source[cursor]) || source[cursor] == ',') { cursor++; continue; }
            int start = cursor++;
            while (cursor < source.Length && (char.IsAsciiDigit(source[cursor]) || source[cursor] == '.' || source[cursor] is 'e' or 'E' ||
                source[cursor] is '+' or '-' && source[cursor - 1] is 'e' or 'E')) cursor++;
            values.Add(Number(source.AsSpan(start, cursor - start)));
            if (values.Count > 10_000) throw new InvalidDataException("SVG 坐标数量超出预算。");
        }
        return values;
    }

    private static Matrix3x2 Transform(string source)
    {
        var result = Matrix3x2.Identity;
        while (!string.IsNullOrWhiteSpace(source))
        {
            source = source.TrimStart(' ', '\t', '\r', '\n', ',');
            int open = source.IndexOf('('), close = source.IndexOf(')');
            if (open <= 0 || close <= open) throw new InvalidDataException("SVG 变换无效。");
            string name = source[..open].Trim();
            var args = Numbers(source[(open + 1)..close]).Select(value => (float)value).ToArray();
            float Radians(float angle) => angle * (MathF.PI / 180);
            var next = (name, args) switch
            {
                ("matrix", [var a, var b, var c, var d, var e, var f]) => new Matrix3x2(a, b, c, d, e, f),
                ("translate", [var x]) => Matrix3x2.CreateTranslation(x, 0), ("translate", [var x, var y]) => Matrix3x2.CreateTranslation(x, y),
                ("scale", [var x]) => Matrix3x2.CreateScale(x), ("scale", [var x, var y]) => Matrix3x2.CreateScale(x, y),
                ("rotate", [var angle]) => Matrix3x2.CreateRotation(Radians(angle)),
                ("rotate", [var angle, var x, var y]) => Matrix3x2.CreateRotation(Radians(angle), new Vector2(x, y)),
                ("skewX", [var angle]) => Matrix3x2.CreateSkew(Radians(angle), 0), ("skewY", [var angle]) => Matrix3x2.CreateSkew(0, Radians(angle)),
                _ => throw new InvalidDataException("SVG 变换类型或坐标无效。")
            };
            result = next * result;
            source = source[(close + 1)..];
        }
        return result;
    }

    private static bool Bounded(Matrix3x2 value) => new[] { value.M11, value.M12, value.M21, value.M22, value.M31, value.M32 }
        .All(coordinate => float.IsFinite(coordinate) && MathF.Abs(coordinate) < 1_000_000);

    private static string Rectangle(XElement node)
    {
        double x = GetNumber(node, "x"), y = GetNumber(node, "y"), w = GetNumber(node, "width"), h = GetNumber(node, "height");
        if (w <= 0 || h <= 0) return "";
        double rx = Math.Clamp(GetNumber(node, "rx", GetNumber(node, "ry")), 0, w / 2);
        double ry = Math.Clamp(GetNumber(node, "ry", GetNumber(node, "rx")), 0, h / 2);
        return rx <= 0 || ry <= 0 ? FormattableString.Invariant($"M{x} {y} h{w} v{h} h{-w} Z") :
            FormattableString.Invariant($"M{x + rx} {y} H{x + w - rx} A{rx} {ry} 0 0 1 {x + w} {y + ry} V{y + h - ry} A{rx} {ry} 0 0 1 {x + w - rx} {y + h} H{x + rx} A{rx} {ry} 0 0 1 {x} {y + h - ry} V{y + ry} A{rx} {ry} 0 0 1 {x + rx} {y} Z");
    }

    private static string Ellipse(XElement node)
    {
        double x = GetNumber(node, "cx"), y = GetNumber(node, "cy"), radius = GetNumber(node, "r");
        double rx = GetNumber(node, "rx", radius), ry = GetNumber(node, "ry", radius);
        return rx <= 0 || ry <= 0 ? "" : FormattableString.Invariant($"M{x + rx} {y} A{rx} {ry} 0 1 0 {x - rx} {y} A{rx} {ry} 0 1 0 {x + rx} {y} Z");
    }

    private static string Polygon(XElement node, bool close)
    {
        var values = Numbers(Attribute(node, "points") ?? "");
        if (values.Count % 2 != 0) throw new InvalidDataException("SVG 折线缺少坐标。");
        return values.Count == 0 ? "" : "M" + string.Join(' ', values.Select(value => value.ToString(CultureInfo.InvariantCulture))) + (close ? " Z" : "");
    }

    private static uint? Color(string source)
    {
        if (source.StartsWith('#') && source.Length is 4 or 5 or 7 or 9)
        {
            var hex = source[1..];
            if (hex.Length is 3 or 4) hex = string.Concat(hex.Select(letter => new string(letter, 2)));
            if (uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value))
                return hex.Length == 6 ? 0xFF000000 | value : value >> 8 | (value & 0xFF) << 24;
        }
        if (source.StartsWith("rgb(", StringComparison.Ordinal) && source.EndsWith(')'))
        {
            var values = source[4..^1].Split(',', StringSplitOptions.TrimEntries);
            if (values.Length == 3)
            {
                uint channel(string value) => (uint)Math.Clamp(Math.Round(value.EndsWith('%') ? Number(value.AsSpan()[..^1]) * 2.55 : Number(value)), 0, 255);
                return 0xFF000000 | channel(values[0]) << 16 | channel(values[1]) << 8 | channel(values[2]);
            }
        }
        var named = System.Drawing.Color.FromName(source);
        return named.IsKnownColor && !named.IsSystemColor ? (uint)named.ToArgb() : null;
    }

    private sealed record SvgStyle(string Color = "black", string Fill = "black", string Stroke = "none", float FillOpacity = 1,
        float StrokeOpacity = 1, float Width = 1, string Cap = "butt", string Join = "miter", float Miter = 4, bool EvenOdd = false, bool Visible = true);
}
