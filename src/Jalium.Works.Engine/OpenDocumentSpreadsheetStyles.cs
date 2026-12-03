using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentSpreadsheet
{
    private sealed partial class Reader
    {
        private readonly Dictionary<string, CellStyle?> _cellStyles = new(StringComparer.Ordinal);
        private Dictionary<string, XElement>? _numberStyles;

        private CellStyle? CellFormat(string? name, string location)
        {
            if (_cellStyles.TryGetValue(name ?? "", out var cached)) return cached;
            var properties = _styles.Get("table-cell", name);
            var definitions = _styles.Inheritance("table-cell", name).ToArray();
            string? dataName = definitions.Select(item => Attr(item, Style + "data-style-name")).FirstOrDefault(value => value is not null);
            var numbers = _numberStyles ??= LoadNumberStyles();
            var (category, code, exact) = WorksheetNumberFormatting.FromOpenDocumentStyle(dataName is null ? null : numbers.GetValueOrDefault(dataName));
            if (!exact || dataName is not null && !numbers.ContainsKey(dataName))
                Loss("ODS-NUMBER-STYLE", location, "部分自定义数字格式、语言或条件需要源文件保留。");
            if (definitions.Any(item => item.Elements(Style + "map").Any()))
                Loss("ODS-CONDITIONAL-STYLE", location, "样式中的条件格式只读取默认格式，规则需要原件保留。");
            double size = Length(properties[Fo + "font-size"]);
            int rotation = Integer(properties[Style + "rotation-angle"]);
            if (rotation is >= 270 and < 360) rotation -= 360;
            if (properties[Style + "glyph-orientation-vertical"] == "0" && properties[Style + "direction"] == "ttb")
                rotation = CellStyle.StackedTextRotation;
            if (rotation is not (>= -90 and <= 90 or CellStyle.StackedTextRotation))
            {
                Loss("ODS-CELL-STYLE", location, "部分旋转角度需要源文件保留。");
                rotation = 0;
            }
            double indent = Length(properties[Fo + "margin-left"]);
            var border = new WorksheetCellBorders(Edge("left"), Edge("top"), Edge("right"), Edge("bottom"),
                Border(properties[Style + "diagonal-bl-tr"]) ?? Border(properties[Style + "diagonal-tl-br"]),
                Border(properties[Style + "diagonal-bl-tr"]) is not null, Border(properties[Style + "diagonal-tl-br"]) is not null);
            var fonts = new WorksheetFontDetails(
                properties[Style + "text-underline-type"] == "double" ? WorksheetUnderline.Double :
                properties[Style + "text-underline-style"] is not (null or "none") ? WorksheetUnderline.Single : WorksheetUnderline.None,
                properties[Style + "text-line-through-style"] is not (null or "none"),
                properties[Style + "text-position"]?.StartsWith("super", StringComparison.Ordinal) == true ? WorksheetFontBaseline.Superscript :
                properties[Style + "text-position"]?.StartsWith("sub", StringComparison.Ordinal) == true ? WorksheetFontBaseline.Subscript :
                WorksheetFontBaseline.Baseline);
            if (properties[Style + "shadow"] is not (null or "none") || properties[Style + "text-outline"] == "true" ||
                properties[Style + "print-content"] == "false" || properties[Style + "cell-protect"] is
                    "formula-hidden" or "protected formula-hidden")
                Loss("ODS-CELL-STYLE", location, "部分单元格显示、阴影或保护样式需要源文件保留。");
            var result = new CellStyle(properties[Fo + "font-weight"] is "bold" or "700" or "800" or "900",
                Color(properties[Fo + "color"]), Color(properties[Fo + "background-color"]), category,
                properties[Fo + "font-style"] is "italic" or "oblique")
            {
                FontFamily = _styles.Font(properties[Fo + "font-family"], properties[Style + "font-name"]),
                PointSize = size is >= 1 and <= 409 ? size : null, NumberFormatCode = code,
                HorizontalAlignment = True(properties[Style + "repeat-content"]) ? CellHorizontalAlignment.Fill : properties[Fo + "text-align"] switch
                {
                    "start" or "left" => CellHorizontalAlignment.Left, "end" or "right" => CellHorizontalAlignment.Right,
                    "center" => CellHorizontalAlignment.Center, "justify" => CellHorizontalAlignment.Justify, _ => CellHorizontalAlignment.General
                },
                VerticalAlignment = properties[Style + "vertical-align"] switch
                {
                    "middle" => CellVerticalAlignment.Center, "top" => CellVerticalAlignment.Top,
                    "justify" => CellVerticalAlignment.Justify, "distributed" => CellVerticalAlignment.Distributed, _ => CellVerticalAlignment.Bottom
                },
                WrapText = properties[Fo + "wrap-option"] == "wrap",
                ShrinkToFit = True(properties[Style + "shrink-to-fit"]),
                TextRotation = rotation, Indent = indent is > 0 and <= 1500 ? (int)Math.Round(indent / 6) : 0,
                Borders = border.IsEmpty ? null : border, FontDetails = fonts.IsDefault ? null : fonts
            };
            return _cellStyles[name ?? ""] = result == new CellStyle() ? null : result;

            WorksheetCellBorder? Edge(string side) => Border(properties[Fo + ("border-" + side)] ?? properties[Fo + "border"]);

            WorksheetCellBorder? Border(string? value)
            {
                if (string.IsNullOrWhiteSpace(value) || value is "none" or "hidden") return null;
                var fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 3 || Color(fields[2]) is not { } rgb)
                {
                    Loss("ODS-CELL-BORDER", location, "部分边框画笔需要源文件保留。");
                    return null;
                }
                double width = Length(fields[0]);
                var line = fields[1] switch
                {
                    "dotted" => WorksheetBorderLine.Dotted, "dashed" => WorksheetBorderLine.Dashed,
                    "dash-dot" => WorksheetBorderLine.DashDot, "dash-dot-dot" => WorksheetBorderLine.DashDotDot,
                    "double" => WorksheetBorderLine.Double, "solid" when width >= 1.7 || fields[0] == "thick" => WorksheetBorderLine.Thick,
                    "solid" when width >= 1.1 || fields[0] == "medium" => WorksheetBorderLine.Medium, "solid" => WorksheetBorderLine.Thin,
                    _ => (WorksheetBorderLine?)null
                };
                if (line is null)
                {
                    Loss("ODS-CELL-BORDER", location, "部分边框画笔需要源文件保留。");
                    return null;
                }
                return new(line.Value, new WorksheetCellColor(WorksheetColorSource.Rgb, rgb));
            }
        }

        private Dictionary<string, XElement> LoadNumberStyles()
        {
            var result = new Dictionary<string, XElement>(StringComparer.Ordinal);
            foreach (var document in new[] { styles, content })
                foreach (var root in new[] { document?.Element(Office + "styles"), document?.Element(Office + "automatic-styles") })
                    foreach (var item in root?.Elements() ?? [])
                        if (item.Name.Namespace == Number && Attr(item, Style + "name") is { Length: > 0 } name)
                            result[name] = item;
            return result;
        }
    }

    private static XElement CellStyleProperties(CellStyle style, WorkbookDocument workbook)
    {
        var palette = workbook.CellPalette ?? WorkbookCellPalette.Default;
        string? fill = style.PatternFill is { } pattern ? pattern.BaseColor(palette) : Color(style.Fill);
        string? vertical = style.VerticalAlignment switch
        {
            CellVerticalAlignment.Center => "middle", CellVerticalAlignment.Top => "top",
            _ => "bottom"
        };
        return new(Style + "table-cell-properties", Attribute(Fo + "background-color", fill ?? "transparent"),
            Attribute(Style + "vertical-align", vertical), Attribute(Fo + "wrap-option", style.WrapText ? "wrap" : "no-wrap"),
            Attribute(Style + "shrink-to-fit", style.ShrinkToFit ? "true" : "false"),
            Attribute(Style + "repeat-content", style.HorizontalAlignment == CellHorizontalAlignment.Fill ? "true" : "false"),
            Attribute(Style + "text-align-source", style.HorizontalAlignment is CellHorizontalAlignment.General or CellHorizontalAlignment.Fill ? "value-type" : "fix"),
            Attribute(Style + "rotation-angle", style.TextRotation is not (0 or CellStyle.StackedTextRotation)
                ? (style.TextRotation + 360) % 360 : null),
            style.TextRotation == CellStyle.StackedTextRotation ? Attribute(Style + "direction", "ttb") : null,
            style.TextRotation == CellStyle.StackedTextRotation ? Attribute(Style + "glyph-orientation-vertical", "0") : null,
            Edge(Fo + "border-left", style.Borders?.Left), Edge(Fo + "border-top", style.Borders?.Top),
            Edge(Fo + "border-right", style.Borders?.Right), Edge(Fo + "border-bottom", style.Borders?.Bottom),
            style.Borders is { DiagonalUp: true } up ? Edge(Style + "diagonal-bl-tr", up.Diagonal) : null,
            style.Borders is { DiagonalDown: true } down ? Edge(Style + "diagonal-tl-br", down.Diagonal) : null);

        XAttribute? Edge(XName attribute, WorksheetCellBorder? border)
        {
            if (border is null) return null;
            (double width, string shape) = border.Line switch
            {
                WorksheetBorderLine.Medium => (1.25, "solid"), WorksheetBorderLine.Thick => (2, "solid"),
                WorksheetBorderLine.Double => (1.25, "double"), WorksheetBorderLine.Hair => (.25, "solid"),
                WorksheetBorderLine.Dashed => (.75, "dashed"), WorksheetBorderLine.MediumDashed => (1.25, "dashed"),
                WorksheetBorderLine.Dotted => (.75, "dotted"),
                WorksheetBorderLine.DashDot or WorksheetBorderLine.MediumDashDot or WorksheetBorderLine.SlantDashDot => (.75, "dash-dot"),
                WorksheetBorderLine.DashDotDot or WorksheetBorderLine.MediumDashDotDot => (.75, "dash-dot-dot"),
                _ => (.75, "solid")
            };
            return Attribute(attribute, $"{Point(width)} {shape} {palette.Resolve(border.Color, "#000000")}");
        }
    }

    private static XElement ParagraphStyleProperties(CellStyle style)
    {
        string? alignment = style.HorizontalAlignment switch
        {
            CellHorizontalAlignment.Left => "start", CellHorizontalAlignment.Right => "end", CellHorizontalAlignment.Center => "center",
            CellHorizontalAlignment.Justify or CellHorizontalAlignment.Distributed => "justify", _ => null
        };
        return new(Style + "paragraph-properties", Attribute(Fo + "text-align", alignment),
            Attribute(Fo + "margin-left", style.Indent > 0 ? Point(style.Indent * 6) : null));
    }

    private static XElement TextStyleProperties(CellStyle style, WorkbookDocument workbook)
    {
        var palette = workbook.CellPalette ?? WorkbookCellPalette.Default;
        string? color = style.FontDetails?.Color is { } foreground ? palette.Resolve(foreground) : Color(style.Color);
        string? family = style.FontFamily ?? (style.FontDetails is { Theme: not WorksheetThemeFontRole.None } font
            ? workbook.FontTheme?.Resolve(font.Theme, font.ThemeScript) : null) ?? workbook.GridFont?.Family;
        string? size = (style.PointSize ?? workbook.GridFont?.Points) is { } points ? Point(points) : null;
        return new(Style + "text-properties",
            Attribute(Fo + "color", color), Attribute(Fo + "font-family", family), Attribute(Fo + "font-size", size),
            Attribute(Fo + "font-weight", style.Bold ? "bold" : "normal"), Attribute(Fo + "font-style", style.Italic ? "italic" : "normal"),
            Attribute(Style + "text-underline-style", style.FontDetails?.Underline is null or WorksheetUnderline.None ? "none" : "solid"),
            style.FontDetails?.Underline is WorksheetUnderline.Double or WorksheetUnderline.DoubleAccounting
                ? Attribute(Style + "text-underline-type", "double") : null,
            style.FontDetails is { StrikeThrough: true } ? Attribute(Style + "text-line-through-style", "solid") : null,
            Attribute(Style + "text-position", style.FontDetails?.Baseline switch
            {
                WorksheetFontBaseline.Superscript => "super 58%", WorksheetFontBaseline.Subscript => "sub 58%", _ => null
            }));
    }
}
