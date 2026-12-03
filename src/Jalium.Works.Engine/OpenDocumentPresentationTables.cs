using System.Collections.Immutable;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private sealed partial class Reader
    {
        private SlideTable ReadTable(XElement source, LogicalBounds frame, string? name, StyleCatalog catalog, string slideLocation)
        {
            string location = string.IsNullOrWhiteSpace(name) ? slideLocation : $"{slideLocation} · {name}";
            var columns = Expand(Axis(source, "table-column"), "number-columns-repeated", SlideTable.MaximumColumns);
            var rows = Expand(Axis(source, "table-row"), "number-rows-repeated", SlideTable.MaximumRows);
            var rowCells = rows.Select(row => Expand(row.Elements().Where(element =>
                element.Name == Table + "table-cell" || element.Name == Table + "covered-table-cell"),
                "number-columns-repeated", SlideTable.MaximumColumns)).ToArray();
            int columnCount = columns.Length == 0 ? rowCells.Select(cells => cells.Length).DefaultIfEmpty().Max() : columns.Length;
            if (columnCount == 0 || rows.Length == 0 || (_tableCells += (long)rows.Length * columnCount) > SlideTable.MaximumDocumentCells)
                throw new InvalidDataException("ODP 表格尺寸为空或超出可编辑单元格预算。");
            var templateName = Value(source, Table + "template-name");
            var template = catalog.TableTemplate(templateName);
            if (templateName is { Length: > 0 })
                Loss("ODP-TABLE-TEMPLATE", location, "表格模板的颜色和线条可作为单元格格式编辑。模板规则本身仅随源文件保留。");
            var widths = Enumerable.Range(0, columnCount).Select(index =>
                AxisLength("table-column", columns.ElementAtOrDefault(index), Style + "column-width", frame.Width / columnCount)).ToImmutableArray();
            var occupied = new bool[rows.Length, columnCount];
            var merges = ImmutableArray.CreateBuilder<SlideTableRange>();
            var result = ImmutableArray.CreateBuilder<SlideTableRow>(rows.Length);
            for (int row = 0; row < rows.Length; row++)
            {
                _token.ThrowIfCancellationRequested();
                var cells = Enumerable.Repeat(new SlideTableCell(), columnCount).ToArray();
                int column = 0;
                foreach (var cell in rowCells[row])
                {
                    if (cell.Name == Table + "covered-table-cell")
                    {
                        if (column < columnCount && !occupied[row, column]) TableLoss();
                        if (cell.Elements(Text + "p").Any(element => !string.IsNullOrWhiteSpace(element.Value))) TableLoss();
                        column++;
                        continue;
                    }
                    while (column < columnCount && occupied[row, column]) column++;
                    if (column >= columnCount) { TableLoss(); break; }
                    var style = catalog.Get("table-cell", TemplateStyle(row, column));
                    style = catalog.Get("table-cell", Value(columns.ElementAtOrDefault(column), Table + "default-cell-style-name"), defaults: false)
                        .Over(style);
                    style = catalog.Get("table-cell", Value(rows[row], Table + "default-cell-style-name"), defaults: false).Over(style);
                    style = catalog.Get("table-cell", Value(cell, Table + "style-name"), defaults: false).Over(style);
                    cells[column] = ReadTableCell(cell, style, catalog, location);

                    int wide = Integer(Value(cell, Table + "number-columns-spanned"), 1), tall = Integer(Value(cell, Table + "number-rows-spanned"), 1);
                    if (wide < 1 || tall < 1 || wide > columnCount - column || tall > rows.Length - row) TableLoss();
                    else if (wide > 1 || tall > 1)
                    {
                        bool overlaps = false;
                        for (int y = row; y < row + tall; y++)
                            for (int x = column; x < column + wide; x++)
                                overlaps |= occupied[y, x];
                        if (overlaps) TableLoss();
                        else
                        {
                            for (int y = row; y < row + tall; y++)
                                for (int x = column; x < column + wide; x++)
                                    occupied[y, x] = true;
                            merges.Add(new(row, column, row + tall - 1, column + wide - 1));
                        }
                    }
                    column++;
                }
                result.Add(new(AxisLength("table-row", rows[row], Style + "row-height", frame.Height / rows.Length), [.. cells]));
            }
            var table = new SlideTable(widths, result.MoveToImmutable()) { Merges = merges.ToImmutable() };
            table.Validate();
            return table;

            double AxisLength(string family, XElement? element, XName property, double fallback)
            {
                var definition = catalog.Get(family, Value(element, Table + "style-name"));
                double value = Length(definition[property], fallback);
                return value > 0 ? value : fallback;
            }

            string? TemplateStyle(int row, int column)
            {
                if (template is null) return null;
                if (row == 0 && Role("first-row") is { } firstRow) return firstRow;
                if (row == rows.Length - 1 && Role("last-row") is { } lastRow) return lastRow;
                if (column == 0 && Role("first-column") is { } firstColumn) return firstColumn;
                if (column == columnCount - 1 && Role("last-column") is { } lastColumn) return lastColumn;
                if (row % 2 == 0 && Role("even-rows", "banding-rows") is { } evenRow) return evenRow;
                if (row % 2 == 1 && Role("odd-rows", "banding-rows") is { } oddRow) return oddRow;
                if (column % 2 == 0 && Role("even-columns", "banding-columns") is { } evenColumn) return evenColumn;
                if (column % 2 == 1 && Role("odd-columns", "banding-columns") is { } oddColumn) return oddColumn;
                return Value(template.Element(Table + "body"), Table + "style-name");

                string? Role(string role, string? setting = null) => True(Value(source, Table + $"use-{setting ?? role}-styles"))
                    ? Value(template.Element(Table + role), Table + "style-name") : null;
            }

            void TableLoss() => Loss("ODP-TABLE-STRUCTURE", location, "表格的部分跨行跨列或隐藏单元格内容不能等价编辑。");
        }

        private SlideTableCell ReadTableCell(XElement cell, Properties properties, StyleCatalog catalog, string location)
        {
            var text = ReadText(cell, properties, catalog, location);
            var first = text?.Paragraphs[0];
            var font = first?.Runs.FirstOrDefault()?.Style ?? ReadRunStyle(properties, catalog, location);
            if (cell.Attribute(Table + "formula") is not null ||
                text?.Paragraphs.Any(paragraph => paragraph.Bullet != SlideBulletKind.None ||
                    paragraph.Runs.Any(run => (run.Style ?? SlideRunStyle.Default) != font) || paragraph.Alignment != first?.Alignment) == true)
                Loss("ODP-TABLE-TEXT", location, "表格单元格使用可编辑的文字和统一字符格式。公式、列表或混合格式仅随源文件保留。");
            var padding = new SlideTableMargins(Padding("left"), Padding("top"), Padding("right"), Padding("bottom"));
            var borders = new SlideTableBorders(Border("left"), Border("right"), Border("top"), Border("bottom"));
            var value = text?.PlainText ?? Value(cell, Office + "string-value") ?? Value(cell, Office + "value") ?? "";
            var background = Color(properties[Fo + "background-color"]) ?? ReadFill(properties, location);
            var anchor = properties[Style + "vertical-align"] switch
            {
                "middle" => SlideCellAnchor.Center, "bottom" => SlideCellAnchor.Bottom, _ => SlideCellAnchor.Top
            };
            var direction = properties[Style + "rotation-angle"]?.TrimEnd('d', 'e', 'g') switch
            {
                "90" => SlideCellDirection.VerticalReversed, "270" or "-90" => SlideCellDirection.Vertical, _ => SlideCellDirection.Horizontal
            };
            return new(value, background, font.Color ?? "#172A24", font.PointSize ?? 16, font.Bold == true, font.Italic, font.LatinFont,
                first?.Alignment ?? Alignment(properties[Fo + "text-align"]) ?? ParagraphAlignment.Left, anchor, direction, borders, padding);

            double Padding(string side) => Bounded(Length(properties[Fo + ("padding-" + side)] ?? properties[Fo + "padding"]), 0, 1_584, location);

            SlideTableBorder? Border(string side)
            {
                var parts = Words(properties[Fo + ("border-" + side)] ?? properties[Fo + "border"]);
                if (parts.Length == 0 || parts.Contains("none")) return null;
                if (!parts.Contains("solid"))
                    Loss("ODP-TABLE-LINE", location, "表格边框的线型会转换为可编辑的实线。");
                var color = parts.Select(Color).FirstOrDefault(value => value is not null);
                var thickness = parts.Select(value => Length(value)).FirstOrDefault(value => value > 0);
                return color is not null && thickness > 0 ? new(color, Math.Min(thickness, 100)) : null;
            }
        }

        private static XElement[] Expand(IEnumerable<XElement> source, string attribute, int maximum)
        {
            var result = new List<XElement>();
            foreach (var element in source)
            {
                int count = Integer(Value(element, Table + attribute), 1);
                if (count < 1 || count > maximum - result.Count) throw new InvalidDataException("ODP 表格的重复行列超出预算。");
                for (int index = 0; index < count; index++) result.Add(element);
            }
            return [.. result];
        }

        private static IEnumerable<XElement> Axis(XElement source, string singular)
        {
            XName name = Table + singular;
            return source.Descendants(name).Where(element => element.Ancestors(Table + "table").FirstOrDefault() == source);
        }
    }
}
