using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string SlideTableUri = "http://schemas.openxmlformats.org/drawingml/2006/table";

    private static XElement? SlideTableElement(XElement shape) => shape.Name.LocalName == "graphicFrame"
        ? Child(Child(Child(shape, "graphic"), "graphicData"), "tbl") : null;

    private sealed class PresentationTableReader(XElement? styles, XElement? scheme, XElement? fonts, XElement? defaults, XElement? colorMap)
    {
        private bool _limited;

        internal (SlideTable Table, bool Limited) Read(XElement table, long remainingCells)
        {
            _limited = false;
            var properties = Child(table, "tblPr");
            var styleId = Child(properties, "tableStyleId")?.Value;
            var style = Child(properties, "tableStyle") ?? Items(styles, "tblStyle")
                .FirstOrDefault(value => styleId is not null && string.Equals(Attr(value, "styleId"), styleId, StringComparison.OrdinalIgnoreCase));
            if ((styleId is not null && style is null) || Enabled(properties, "rtl") || Child(style, "tblBg") is not null)
                _limited = true;

            var widths = Items(Child(table, "tblGrid"), "gridCol").Take(SlideTable.MaximumColumns + 1)
                .Select(column => Number(Attr(column, "w")) / EmuPerPoint).ToImmutableArray();
            var sourceRows = Items(table, "tr").Take(SlideTable.MaximumRows + 1).ToArray();
            if (widths.Length is < 1 or > SlideTable.MaximumColumns || sourceRows.Length is < 1 or > SlideTable.MaximumRows ||
                (long)widths.Length * sourceRows.Length > remainingCells)
                throw new InvalidDataException("表格超出可编辑的行列或文档预算，仍随原件保留。");

            var rows = ImmutableArray.CreateBuilder<SlideTableRow>(sourceRows.Length);
            var merges = ImmutableArray.CreateBuilder<SlideTableRange>();
            var covered = new bool[sourceRows.Length, widths.Length];
            for (int row = 0; row < sourceRows.Length; row++)
            {
                var sourceCells = Items(sourceRows[row], "tc").Take(widths.Length + 1).ToArray();
                if (sourceCells.Length != widths.Length)
                    throw new InvalidDataException("幻灯片表格网格缺少单元格，仍随原件保留。");
                var cells = ImmutableArray.CreateBuilder<SlideTableCell>(widths.Length);
                for (int column = 0; column < widths.Length; column++)
                {
                    var source = sourceCells[column];
                    bool hidden = Enabled(source, "hMerge") || Enabled(source, "vMerge");
                    if (hidden != covered[row, column])
                        throw new InvalidDataException("幻灯片表格的合并标记与网格不一致，仍随原件保留。");
                    if (hidden)
                    {
                        if (ChildrenDeep(Child(source, "txBody"), "t").Any(text => text.Value.Length > 0))
                            _limited = true;
                    }
                    else
                    {
                        int rowSpan = Span(source, "rowSpan", sourceRows.Length - row);
                        int columnSpan = Span(source, "gridSpan", widths.Length - column);
                        if (rowSpan > 1 || columnSpan > 1)
                        {
                            merges.Add(new(row, column, row + rowSpan - 1, column + columnSpan - 1));
                            for (int y = row; y < row + rowSpan; y++)
                                for (int x = column; x < column + columnSpan; x++)
                                    if (x != column || y != row)
                                    {
                                        if (covered[y, x])
                                            throw new InvalidDataException("幻灯片表格含有重叠的合并网格。");
                                        covered[y, x] = true;
                                    }
                        }
                    }
                    cells.Add(ReadCell(source, StyleCell(style, properties, row, column, sourceRows.Length, widths.Length), hidden));
                }
                rows.Add(new(Number(Attr(sourceRows[row], "h")) / EmuPerPoint, cells.MoveToImmutable()));
            }
            var result = new SlideTable(widths, rows.MoveToImmutable()) { Merges = merges.ToImmutable() };
            result.Validate();
            if (style is not null)
                result = ResolveSharedBorders(result, sourceRows);
            return (result, _limited);
        }

        private static SlideTable ResolveSharedBorders(SlideTable table, XElement[] sourceRows)
        {
            var groups = table.MergeMap();
            var rows = table.Rows.ToBuilder();
            for (int row = 0; row < table.RowCount; row++)
            {
                var cells = rows[row].Cells.ToBuilder();
                var source = Items(sourceRows[row], "tc").ToArray();
                for (int column = 0; column < table.ColumnCount; column++)
                {
                    var range = groups[row, column] ?? new(row, column, row, column);
                    if (row != range.Top || column != range.Left)
                        continue;
                    var cell = cells[column];
                    var edges = cell.Borders ?? new();
                    var direct = Child(source[column], "tcPr");
                    var resolved = new SlideTableBorders(
                        Shared("lnL", edges.Left, Neighbor(row, column - 1)?.Right),
                        Shared("lnR", edges.Right, Neighbor(row, range.Right + 1)?.Left),
                        Shared("lnT", edges.Top, Neighbor(row - 1, column)?.Bottom),
                        Shared("lnB", edges.Bottom, Neighbor(range.Bottom + 1, column)?.Top));
                    if (resolved != edges)
                        cells[column] = cell with { Borders = resolved };

                    SlideTableBorder? Shared(string key, SlideTableBorder? carried, SlideTableBorder? adjacent)
                        => Child(direct, key) is null && adjacent is not null && (carried is null || adjacent.Width > carried.Width)
                            ? adjacent : carried;
                }
                rows[row] = rows[row] with { Cells = cells.ToImmutable() };
            }
            return table with { Rows = rows.ToImmutable() };

            SlideTableBorders? Neighbor(int row, int column)
            {
                if (row < 0 || row >= table.RowCount || column < 0 || column >= table.ColumnCount)
                    return null;
                var range = groups[row, column];
                return table.Rows[range?.Top ?? row].Cells[range?.Left ?? column].Borders;
            }
        }

        private static int Span(XElement cell, string name, int maximum)
        {
            if (Attr(cell, name) is not { } value)
                return 1;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count < 1 || count > maximum)
                throw new InvalidDataException("幻灯片表格的合并尺寸超出网格。");
            return count;
        }

        private SlideTableCell StyleCell(XElement? style, XElement? properties, int row, int column, int rows, int columns)
        {
            var font = ResolveFont(Attr(Child(defaults, "latin"), "typeface"));
            var cell = new SlideTableCell(Color: ResolveColor(Child(defaults, "solidFill")?.Elements().FirstOrDefault()) ?? "#172A24",
                PointSize: Math.Clamp(Number(Attr(defaults, "sz"), 1800) / 100, 1, 400), Font: font);
            if (style is null)
                return cell;

            bool firstRow = Enabled(properties, "firstRow"), lastRow = Enabled(properties, "lastRow");
            bool firstColumn = Enabled(properties, "firstCol"), lastColumn = Enabled(properties, "lastCol");
            cell = Apply(Child(style, "wholeTbl"), cell);
            if (Enabled(properties, "bandRow") && (!firstRow || row > 0) && (!lastRow || row < rows - 1))
                cell = Apply(Child(style, (row - (firstRow ? 1 : 0)) % 2 == 0 ? "band1H" : "band2H"), cell);
            if (Enabled(properties, "bandCol") && (!firstColumn || column > 0) && (!lastColumn || column < columns - 1))
                cell = Apply(Child(style, (column - (firstColumn ? 1 : 0)) % 2 == 0 ? "band1V" : "band2V"), cell);
            if (firstColumn && column == 0)
                cell = Apply(Child(style, "firstCol"), cell);
            if (lastColumn && column == columns - 1)
                cell = Apply(Child(style, "lastCol"), cell);
            if (firstRow && row == 0)
                cell = Apply(Child(style, "firstRow"), cell);
            if (lastRow && row == rows - 1)
                cell = Apply(Child(style, "lastRow"), cell);
            string? vertical = row == 0 && firstRow ? "n" : row == rows - 1 && lastRow ? "s" : null;
            string? horizontal = column == 0 && firstColumn ? "w" : column == columns - 1 && lastColumn ? "e" : null;
            return vertical is not null && horizontal is not null ? Apply(Child(style, vertical + horizontal + "Cell"), cell) : cell;

            SlideTableCell Apply(XElement? section, SlideTableCell value)
            {
                var text = Child(section, "tcTxStyle");
                var shading = Child(section, "tcStyle");
                var borders = Child(shading, "tcBdr");
                if (Child(shading, "fillRef") is not null || Child(shading, "cell3D") is not null ||
                    Items(borders, "tl2br").Any() || Items(borders, "tr2bl").Any())
                    _limited = true;
                return value with
                {
                    Fill = ReadFill(Child(shading, "fill"), value.Fill),
                    Color = ResolveColor(text?.Elements().FirstOrDefault(el => el.Name.LocalName is not ("font" or "fontRef" or "extLst"))) ?? value.Color,
                    Bold = State(Attr(text, "b"), value.Bold),
                    Italic = State(Attr(text, "i"), value.Italic),
                    Font = Attr(Child(text, "fontRef"), "idx") switch
                    {
                        "major" => ResolveFont("+mj-lt") ?? value.Font,
                        "minor" => ResolveFont("+mn-lt") ?? value.Font,
                        _ => value.Font
                    },
                    Borders = new(
                        Edge(Child(borders, column == 0 ? "left" : "insideV"), value.Borders?.Left),
                        Edge(Child(borders, column == columns - 1 ? "right" : "insideV"), value.Borders?.Right),
                        Edge(Child(borders, row == 0 || Child(borders, "top") is not null ? "top" : "insideH"), value.Borders?.Top),
                        Edge(Child(borders, row == rows - 1 || Child(borders, "bottom") is not null ? "bottom" : "insideH"), value.Borders?.Bottom))
                };
            }

            SlideTableBorder? Edge(XElement? edge, SlideTableBorder? fallback)
            {
                if (Child(edge, "lnRef") is not null)
                    _limited = true;
                return ReadLine(Child(edge, "ln"), fallback);
            }
        }

        private SlideTableCell ReadCell(XElement source, SlideTableCell baseline, bool hidden)
        {
            var body = Child(source, "txBody");
            var properties = Child(source, "tcPr");
            var paragraphs = Items(body, "p").ToArray();
            string text = hidden ? "" : string.Join('\n', paragraphs.Select(paragraph => string.Concat(paragraph.Elements().Select(run =>
                run.Name.LocalName == "br" ? "\n" : Child(run, "t")?.Value ?? ""))));
            var paragraphProperties = Child(paragraphs.FirstOrDefault(), "pPr");
            var paragraphDefault = ReadFont(Child(paragraphProperties, "defRPr"), baseline);
            var formats = paragraphs.SelectMany(para => Items(para, "r").Select(run => ReadFont(Child(run, "rPr"),
                ReadFont(Child(Child(para, "pPr"), "defRPr"), baseline)))).Distinct().Take(2).ToArray();
            if (formats.Length > 1 || paragraphs.Any(para => Attr(Child(para, "pPr"), "algn") != Attr(paragraphProperties, "algn")) ||
                ChildrenDeep(body, "fld").Any() || ChildrenDeep(body, "hlinkClick").Any() ||
                paragraphs.Any(para => Child(para, "pPr")?.Elements().Any(el => el.Name.LocalName is not ("defRPr" or "buNone")) == true) ||
                properties?.Elements().Any(el => el.Name.LocalName is "lnTlToBr" or "lnBlToTr" or "cell3D") == true)
                _limited = true;

            var margin = new SlideTableMargins(Number(Attr(properties, "marL"), Emu(7.2)) / EmuPerPoint,
                Number(Attr(properties, "marT"), Emu(3.6)) / EmuPerPoint,
                Number(Attr(properties, "marR"), Emu(7.2)) / EmuPerPoint,
                Number(Attr(properties, "marB"), Emu(3.6)) / EmuPerPoint);
            if (margin.Left is < 0 or > 1000 || margin.Right is < 0 or > 1000 || margin.Top is < 0 or > 1000 || margin.Bottom is < 0 or > 1000)
            {
                margin = new();
                _limited = true;
            }
            string? direction = Attr(properties, "vert") ?? Attr(Child(body, "bodyPr"), "vert");
            string? anchor = Attr(properties, "anchor");
            string? align = Attr(paragraphProperties, "algn");
            if (direction is not (null or "horz" or "vert" or "vert270") || anchor is not (null or "t" or "ctr" or "b") ||
                align is not (null or "l" or "ctr" or "r" or "just") || Enabled(properties, "anchorCtr"))
                _limited = true;
            var edges = new SlideTableBorders(
                ReadLine(Child(properties, "lnL"), baseline.Borders?.Left), ReadLine(Child(properties, "lnR"), baseline.Borders?.Right),
                ReadLine(Child(properties, "lnT"), baseline.Borders?.Top), ReadLine(Child(properties, "lnB"), baseline.Borders?.Bottom));
            return (formats.FirstOrDefault() ?? paragraphDefault) with
            {
                Text = text,
                Fill = ReadFill(properties, baseline.Fill),
                Alignment = align switch { "ctr" => ParagraphAlignment.Center, "r" => ParagraphAlignment.Right, "just" => ParagraphAlignment.Justify, _ => ParagraphAlignment.Left },
                Anchor = anchor switch { "ctr" => SlideCellAnchor.Center, "b" => SlideCellAnchor.Bottom, _ => SlideCellAnchor.Top },
                Direction = direction switch { "vert" => SlideCellDirection.Vertical, "vert270" => SlideCellDirection.VerticalReversed, _ => SlideCellDirection.Horizontal },
                Borders = edges == new SlideTableBorders() ? null : edges,
                Margins = margin == new SlideTableMargins() ? null : margin
            };
        }

        private SlideTableCell ReadFont(XElement? properties, SlideTableCell fallback)
        {
            if (Attr(properties, "u") is not (null or "none") || Attr(properties, "strike") is not (null or "noStrike") ||
                Attr(properties, "baseline") is not (null or "0"))
                _limited = true;
            return fallback with
            {
                PointSize = Math.Clamp(Number(Attr(properties, "sz"), fallback.PointSize * 100) / 100, 1, 400),
                Bold = State(Attr(properties, "b"), fallback.Bold),
                Italic = State(Attr(properties, "i"), fallback.Italic),
                Font = ResolveFont(Attr(Child(properties, "latin"), "typeface")) ?? fallback.Font,
                Color = ReadFill(properties, fallback.Color) ?? fallback.Color
            };
        }

        private string? ResolveFont(string? name)
        {
            name = name switch
            {
                "+mj-lt" => Attr(Child(Child(fonts, "majorFont"), "latin"), "typeface"),
                "+mn-lt" => Attr(Child(Child(fonts, "minorFont"), "latin"), "typeface"),
                _ => name
            };
            return name is { Length: > 0 and <= 180 } ? name : null;
        }

        private SlideTableBorder? ReadLine(XElement? line, SlideTableBorder? fallback)
        {
            if (line is null)
                return fallback;
            if (Attr(line, "cmpd") is not (null or "sng") || Attr(Child(line, "prstDash"), "val") is not (null or "solid") || Child(line, "custDash") is not null)
                _limited = true;
            double width = Number(Attr(line, "w"), (fallback?.Width ?? 1) * EmuPerPoint) / EmuPerPoint;
            return ReadFill(line, fallback?.Color ?? "#172A24") is { } color && width > 0 ? new SlideTableBorder(color, Math.Min(width, 100)) : null;
        }

        private string? ReadFill(XElement? container, string? fallback)
        {
            if (Child(container, "noFill") is not null)
                return null;
            if (container?.Elements().Any(el => el.Name.LocalName is "gradFill" or "pattFill" or "blipFill" or "grpFill") == true)
                _limited = true;
            return Child(container, "solidFill") is { } fill ? ResolveColor(fill.Elements().FirstOrDefault()) ?? fallback : fallback;
        }

        private string? ResolveColor(XElement? color)
        {
            if (color is null)
                return null;
            string? value = Attr(color, "val");
            if (color.Name.LocalName == "schemeClr" && value is not null)
            {
                string key = Attr(colorMap, value) ?? (value switch { "bg1" => "lt1", "bg2" => "lt2", "tx1" => "dk1", "tx2" => "dk2", _ => value });
                var paletteEntry = Child(scheme, key)?.Elements().FirstOrDefault();
                value = paletteEntry?.Name.LocalName == "sysClr" ? Attr(paletteEntry, "lastClr") : Attr(paletteEntry, "val");
            }
            else if (color.Name.LocalName == "sysClr")
                value = Attr(color, "lastClr");
            else if (color.Name.LocalName == "prstClr")
                value = value switch { "black" => "000000", "white" => "FFFFFF", _ => null };
            if (HexColor(value) is not { } rgb)
            {
                _limited = true;
                return null;
            }
            foreach (var transform in color.Elements())
            {
                if (transform.Name.LocalName is not ("tint" or "shade"))
                {
                    _limited = true;
                    continue;
                }
                double fraction = Math.Clamp(Number(Attr(transform, "val"), 100_000) / 100_000, 0, 1);
                double target = transform.Name.LocalName == "tint" ? 1 : 0;
                rgb = $"#{Component(1):X2}{Component(3):X2}{Component(5):X2}";
                int Component(int index)
                {
                    double encoded = int.Parse(rgb.AsSpan(index, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
                    double linear = encoded <= .04045 ? encoded / 12.92 : Math.Pow((encoded + .055) / 1.055, 2.4);
                    double mixed = linear * fraction + target * (1 - fraction);
                    double sRgb = mixed <= .0031308 ? mixed * 12.92 : 1.055 * Math.Pow(mixed, 1 / 2.4) - .055;
                    return (int)Math.Round(sRgb * 255);
                }
            }
            return rgb;
        }

        private static bool Enabled(XElement? value, string name) => State(Attr(value, name), false);
        private static bool State(string? value, bool fallback) => value switch { "true" or "1" or "on" => true, "false" or "0" or "off" => false, _ => fallback };
    }

    private static XElement WriteSlideTable(SlideObject item, SlideTable table, int id, XElement? action)
    {
        var bounds = item.Bounds;
        var groups = table.MergeMap();
        long[] widths = ScaledEmus(table.ColumnWidths, bounds.Width);
        long[] heights = ScaledEmus(table.Rows.Select(row => row.Height), bounds.Height);
        var rows = new List<XElement>(table.RowCount);
        for (int row = 0; row < table.RowCount; row++)
        {
            var element = new XElement(A + "tr", new XAttribute("h", heights[row]));
            for (int column = 0; column < table.ColumnCount; column++)
            {
                var span = groups[row, column] ?? new(row, column, row, column);
                var cell = table.Rows[row].Cells[column];
                element.Add(new XElement(A + "tc",
                    span.Top == row && span.Bottom > row ? new XAttribute("rowSpan", span.Bottom - row + 1) : null,
                    span.Left == column && span.Right > column ? new XAttribute("gridSpan", span.Right - column + 1) : null,
                    span.Left < column ? new XAttribute("hMerge", 1) : null,
                    span.Top < row ? new XAttribute("vMerge", 1) : null,
                    WriteCellText(cell), WriteCellProperties(cell)));
            }
            rows.Add(element);
        }
        return new XElement(P + "graphicFrame",
            new XElement(P + "nvGraphicFramePr",
                new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"Table {id - 1}"),
                    item.AlternateText.Length > 0 ? new XAttribute("descr", item.AlternateText) : null, action),
                new XElement(P + "cNvGraphicFramePr", new XElement(A + "graphicFrameLocks", new XAttribute("noGrp", 1))),
                new XElement(P + "nvPr")),
            new XElement(P + "xfrm", item.Rotation != 0 ? new XAttribute("rot", (int)Math.Round(item.Rotation % 360 * 60_000)) : null,
                XY("off", bounds.X, bounds.Y), new XElement(A + "ext", new XAttribute("cx", widths.Sum()), new XAttribute("cy", heights.Sum()))),
            new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", SlideTableUri),
                new XElement(A + "tbl", new XElement(A + "tblPr"),
                    new XElement(A + "tblGrid", widths.Select(width => new XElement(A + "gridCol", new XAttribute("w", width)))), rows))));

        static long[] ScaledEmus(IEnumerable<double> sizes, double extent)
        {
            var measures = sizes.ToArray();
            double scale = extent / measures.Sum();
            long previous = 0;
            double position = 0;
            return measures.Select(size =>
            {
                position += size * scale;
                var edge = Math.Max(previous + 1, Emu(position));
                var length = edge - previous;
                previous = edge;
                return length;
            }).ToArray();
        }

        static XElement WriteCellText(SlideTableCell cell)
        {
            string alignment = cell.Alignment switch { ParagraphAlignment.Center => "ctr", ParagraphAlignment.Right => "r", ParagraphAlignment.Justify => "just", _ => "l" };
            return new XElement(A + "txBody", new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
                cell.Text.ReplaceLineEndings("\n").Split('\n').Select(text => new XElement(A + "p",
                    new XElement(A + "pPr", new XAttribute("algn", alignment), Font("defRPr")),
                    text.Length > 0 ? new XElement(A + "r", Font("rPr"), Literal(A + "t", text)) : null)));

            XElement Font(string name) => new(A + name, new XAttribute("sz", (int)Math.Round(cell.PointSize * 100)),
                new XAttribute("b", cell.Bold ? 1 : 0), new XAttribute("i", cell.Italic ? 1 : 0), SolidFill(cell.Color),
                cell.Font is { Length: > 0 } font ? new XElement(A + "latin", new XAttribute("typeface", font)) : null);
        }

        static XElement WriteCellProperties(SlideTableCell cell) => new(A + "tcPr",
            new XAttribute("anchor", cell.Anchor switch { SlideCellAnchor.Center => "ctr", SlideCellAnchor.Bottom => "b", _ => "t" }),
            new XAttribute("vert", cell.Direction switch { SlideCellDirection.Vertical => "vert", SlideCellDirection.VerticalReversed => "vert270", _ => "horz" }),
            cell.Margins is { } margin ? new XAttribute[] { new("marL", Emu(margin.Left)), new("marR", Emu(margin.Right)),
                new("marT", Emu(margin.Top)), new("marB", Emu(margin.Bottom)) } : null,
            Line("lnL", cell.Borders?.Left), Line("lnR", cell.Borders?.Right), Line("lnT", cell.Borders?.Top), Line("lnB", cell.Borders?.Bottom),
            cell.Fill is { } fill ? SolidFill(fill) : new XElement(A + "noFill"));

        static XElement Line(string name, SlideTableBorder? border) => new(A + name, border is null ? null : new XAttribute("w", Emu(border.Width)),
            border is null ? new XElement(A + "noFill") : SolidFill(border.Color));
    }
}
