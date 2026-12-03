using System.Collections.Immutable;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private const int MaximumTableColumns = 63;
    private const int MaximumTableRows = 12_000;

    private sealed partial class Reader
    {
        private long _tableCells;

        private void ReadTable(XElement source, Guid? after, Guid? parent, int depth)
        {
            if (depth > TextTableHierarchy.MaximumDepth || _tableId >= TextTableHierarchy.MaximumTables)
                throw new InvalidDataException("ODT 表格数量或嵌套层级超出预算。");
            string key = $"table:{_tableId++}";
            int position = _tables.Count;
            var tableStyle = _styles.Get("table", Attr(source, Table + "style-name"));
            var columns = new List<double>();
            foreach (var column in TableParts(source, Table + "table-column", false))
            {
                var style = _styles.Get("table-column", Attr(column.Item, Table + "style-name"));
                var count = Repeat(column.Item, Table + "number-columns-repeated", MaximumTableColumns);
                if (columns.Count > MaximumTableColumns - count) throw InvalidTable();
                double width = Length(style[Style + "column-width"]);
                columns.AddRange(Enumerable.Repeat(width, count));
            }
            var rows = new List<(XElement Item, bool Header)>();
            int columnCount = columns.Count;
            foreach (var row in TableParts(source, Table + "table-row", false))
            {
                int count = Repeat(row.Item, Table + "number-rows-repeated", MaximumTableRows);
                if (rows.Count > MaximumTableRows - count) throw InvalidTable();
                int slots = 0;
                foreach (var item in Cells(row.Item))
                {
                    slots += Repeat(item, Table + "number-columns-repeated", MaximumTableColumns);
                    if (slots > MaximumTableColumns) throw InvalidTable();
                }
                columnCount = Math.Max(columnCount, slots);
                rows.AddRange(Enumerable.Repeat(row, count));
            }
            if (rows.Count == 0 || columnCount == 0 || (_tableCells += (long)rows.Count * columnCount) > DocumentValidation.MaximumCells)
                throw InvalidTable();

            double? directWidth = ValidLength(tableStyle[Style + "width"], value => value is >= 1 and <= 907_200);
            double? relativeWidth = Ratio(tableStyle[Style + "rel-width"]);
            double available = Math.Max(1, _page.Width - _page.Left - _page.Right);
            double widthFallback = Math.Clamp((directWidth ?? available * (relativeWidth ?? 1)) / columnCount, 1, 14_400);
            var widths = Enumerable.Range(0, columnCount).Select(i => i < columns.Count && columns[i] is >= 1 and <= 14_400
                ? columns[i] : widthFallback).ToImmutableArray();
            var merges = ImmutableArray.CreateBuilder<CellRange>();
            var data = ImmutableArray.CreateBuilder<TextTableRow>(rows.Count);
            var coverage = new CellRange?[rows.Count, columnCount];
            for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                token.ThrowIfCancellationRequested();
                var (row, header) = rows[rowIndex];
                var cells = ImmutableArray.CreateBuilder<TextTableCell>();
                int column = 0;
                foreach (var element in Cells(row))
                {
                    int count = Repeat(element, Table + "number-columns-repeated", MaximumTableColumns);
                    for (int instance = 0; instance < count; instance++, column++)
                    {
                        string cellKey = $"{key}:row:{rowIndex}:cell:{column}";
                        if (element.Name == Table + "covered-table-cell")
                        {
                            if (coverage[rowIndex, column] is not { } covered) throw InvalidTable();
                            if (covered.Top < rowIndex && covered.Left == column)
                                cells.Add(new(Id(element, cellKey), [EmptyParagraph(cellKey + ":continuation", element.Element(Text + "p"))],
                                    covered.Right - covered.Left + 1));
                            if (element.Elements().Any(item => item.Name != Text + "p" || !string.IsNullOrEmpty(item.Value) || item.HasElements))
                                Loss("ODT-COVERED-CELL", "表格合并", "合并区域内部的隐藏单元格内容需要原件保留。");
                            continue;
                        }
                        if (coverage[rowIndex, column] is not null) throw InvalidTable();
                        int span = Repeat(element, Table + "number-columns-spanned", columnCount - column);
                        int height = Repeat(element, Table + "number-rows-spanned", rows.Count - rowIndex);
                        var range = new CellRange(new(rowIndex, column), new(rowIndex + height - 1, column + span - 1));
                        if (height > 1) merges.Add(range);
                        if (span > 1 || height > 1)
                            for (int r = range.Top; r <= range.Bottom; r++)
                                for (int c = range.Left; c <= range.Right; c++)
                                {
                                    if (coverage[r, c] is not null) throw InvalidTable();
                                    coverage[r, c] = range;
                                }
                        Guid cellId = Id(element, cellKey);
                        var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
                        ReadBlocks(element, paragraphs, cellId, depth);
                        if (paragraphs.Count == 0) paragraphs.Add(EmptyParagraph(cellKey + ":empty"));
                        if (element.Attribute(Table + "formula") is not null)
                            Loss("ODT-TABLE-FORMULA", "表格", "单元格公式保留显示结果，公式语义需要原件保留。");
                        string? styleName = Attr(element, Table + "style-name") ?? Attr(row, Table + "default-cell-style-name");
                        var style = _styles.Get("table-cell", styleName);
                        cells.Add(new TextTableCell(cellId, paragraphs.ToImmutable(), span, Color(style[Fo + "background-color"]))
                        {
                            Borders = Borders(style), Margins = Padding(style),
                            VerticalAlignment = style[Style + "vertical-align"] switch
                            {
                                "middle" => TextTableVerticalAlignment.Center, "bottom" => TextTableVerticalAlignment.Bottom,
                                _ => TextTableVerticalAlignment.Top
                            }
                        });
                    }
                }
                for (; column < columnCount; column++)
                {
                    if (coverage[rowIndex, column] is not null) throw InvalidTable();
                    string empty = $"{key}:row:{rowIndex}:missing:{column}";
                    cells.Add(new(Id(null, empty), [EmptyParagraph(empty + ":empty")]));
                }
                var rowStyle = _styles.Get("table-row", Attr(row, Table + "style-name"));
                if (Length(rowStyle[Style + "row-height"], 0) > 0 || Length(rowStyle[Style + "min-row-height"], 0) > 0)
                    Loss("ODT-ROW-HEIGHT", "表格行", "指定的行高会按可编辑内容重新计算。");
                data.Add(new TextTableRow(Id(row, $"{key}:row:{rowIndex}"), cells.ToImmutable(), header)
                {
                    KeepTogether = rowStyle[Fo + "keep-together"] switch { "always" => true, "auto" => false, _ => null }
                });
            }
            _tables.Insert(position, new TextTable(Id(source, key), after, widths, data.MoveToImmutable())
            {
                ParentCellId = parent, VerticalMerges = merges.ToImmutable(),
                PreferredWidth = relativeWidth is >= 0 and <= 6.5534 ? new(TextTableWidthUnit.Percent, relativeWidth.Value * 100) :
                    directWidth is { } points ? new(TextTableWidthUnit.Points, points) : null
            });
        }

        private TextTableBorders? Borders(Properties properties)
        {
            var top = Border("top");
            var left = Border("left");
            var bottom = Border("bottom");
            var right = Border("right");
            return top is null && left is null && bottom is null && right is null ? null : new(top, left, bottom, right);

            TextTableBorder? Border(string side)
            {
                string? source = properties[Fo + ("border-" + side)] ?? properties[Fo + "border"];
                if (source is null) return null;
                if (source is "none" or "hidden") return TextTableBorder.Nil;
                string[] parts = source.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3 && Color(parts[2]) is { } color && Length(parts[0]) is var points && double.IsFinite(points))
                {
                    var style = parts[1] switch
                    {
                        "solid" => TextTableBorderStyle.Single, "dotted" => TextTableBorderStyle.Dotted,
                        "dashed" => TextTableBorderStyle.Dashed, "double" => TextTableBorderStyle.Double,
                        _ => TextTableBorderStyle.None
                    };
                    if (style != TextTableBorderStyle.None) return new(style, (int)Math.Clamp(Math.Round(points * 8), 2, 96), color);
                }
                Loss("ODT-TABLE-BORDER", "表格边框", "部分复合边框需要原件保留其样式。");
                return null;
            }
        }

        private static TextTableMargins? Padding(Properties properties)
        {
            var margin = new TextTableMargins(Padding("left"), Padding("top"), Padding("right"), Padding("bottom"));
            return margin == new TextTableMargins() || !margin.IsValid ? null : margin;

            double? Padding(string side) => ValidLength(properties[Fo + ("padding-" + side)] ?? properties[Fo + "padding"], points => points >= 0);
        }

        private static IEnumerable<(XElement Item, bool Header)> TableParts(XElement table, XName type, bool header, int depth = 0)
        {
            if (depth > 16) throw InvalidTable();
            foreach (var item in table.Elements())
            {
                if (item.Name == type) yield return (item, header);
                else if (item.Name.Namespace == Table && item.Name.LocalName is "table-columns" or "table-column-group" or
                    "table-header-columns" or "table-rows" or "table-row-group" or "table-header-rows")
                    foreach (var nested in TableParts(item, type, header || item.Name == Table + "table-header-rows", depth + 1))
                        yield return nested;
            }
        }

        private static IEnumerable<XElement> Cells(XElement row) => row.Elements()
            .Where(item => item.Name == Table + "table-cell" || item.Name == Table + "covered-table-cell");

        private static InvalidDataException InvalidTable() => new("ODT 表格的重复、跨度或网格尺寸无效，或超出可编辑容量。");
    }
}
