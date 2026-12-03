using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private sealed partial class Writer
    {
        private XElement WriteTable(TextTable table)
        {
            var width = table.PreferredWidth;
            var absolute = width is { Unit: TextTableWidthUnit.Points, Value: > 0 } ? width.Value : table.ColumnWidths.Sum();
            var format = _bodyStyles.RegisterWithMaster("table", null, InitialMaster(), new XElement(Style + "table-properties",
                LengthAttribute(Style + "width", absolute),
                width is { Unit: TextTableWidthUnit.Percent, Value: > 0 } ? Attribute(Style + "rel-width", Percent(width.Value)) : null,
                Attribute(Table + "align", "left")));
            var grid = new TextTableGrid(table);
            int headers = table.RepeatingHeaderRowCount;
            return new XElement(Table + "table", XmlId(table.Id), Attribute(Table + "name", IdentityPrefix + table.Id.ToString("N")),
                Attribute(Table + "style-name", format), table.ColumnWidths.Select(points => new XElement(Table + "table-column",
                    Attribute(Table + "style-name", _bodyStyles.Register("table-column", null, new XElement(Style + "table-column-properties",
                        LengthAttribute(Style + "column-width", points)))))),
                headers == 0 ? null : new XElement(Table + "table-header-rows", Enumerable.Range(0, headers).Select(Row)),
                Enumerable.Range(headers, table.Rows.Length - headers).Select(Row));

            XElement Row(int index)
            {
                token.ThrowIfCancellationRequested();
                var row = table.Rows[index];
                string? style = row.KeepTogether is { } keep ? _bodyStyles.Register("table-row", null,
                    new XElement(Style + "table-row-properties", Attribute(Fo + "keep-together", keep ? "always" : "auto"))) : null;
                return new XElement(Table + "table-row", XmlId(row.Id), Attribute(Table + "style-name", style),
                    grid.Row(index).SelectMany(slot => Cell(slot, row)));
            }

            IEnumerable<XElement> Cell(TextTableSlot slot, TextTableRow row)
            {
                var cell = slot.Cell;
                if (slot.IsOwner)
                {
                    var margins = cell.Margins ?? row.CellMargins ?? table.CellMargins;
                    var properties = new XElement(Style + "table-cell-properties", Attribute(Fo + "background-color", Color(cell.Fill)),
                        Attribute(Style + "vertical-align", cell.VerticalAlignment switch
                        {
                            TextTableVerticalAlignment.Center => "middle", TextTableVerticalAlignment.Bottom => "bottom", _ => null
                        }),
                        LengthAttribute(Fo + "padding-left", margins?.Left), LengthAttribute(Fo + "padding-top", margins?.Top),
                        LengthAttribute(Fo + "padding-right", margins?.Right), LengthAttribute(Fo + "padding-bottom", margins?.Bottom),
                        Border("top", cell.Borders?.Top), Border("left", cell.Borders?.Left),
                        Border("bottom", cell.Borders?.Bottom), Border("right", cell.Borders?.Right));
                    string? style = _bodyStyles.Register("table-cell", null, properties.HasAttributes ? properties : null);
                    int height = slot.Range.Bottom - slot.Range.Top + 1;
                    yield return new XElement(Table + "table-cell", XmlId(cell.Id), Attribute(Table + "style-name", style),
                        height > 1 ? Attribute(Table + "number-rows-spanned", height) : null,
                        cell.ColumnSpan > 1 ? Attribute(Table + "number-columns-spanned", cell.ColumnSpan) : null,
                        Flow(cell.Paragraphs, cell.Id));
                }
                else
                {
                    yield return new XElement(Table + "covered-table-cell", XmlId(cell.Id),
                        new XElement(Text + "p", XmlId(cell.Paragraphs[0].Id)));
                }
                for (int i = 1; i < cell.ColumnSpan; i++) yield return new XElement(Table + "covered-table-cell");
            }

            static XAttribute? Border(string side, TextTableBorder? edge)
            {
                if (edge is null) return null;
                if (!edge.Visible) return Attribute(Fo + ("border-" + side), "none");
                var kind = edge.Style switch
                {
                    TextTableBorderStyle.Double => "double", TextTableBorderStyle.Dashed => "dashed",
                    TextTableBorderStyle.Dotted => "dotted", _ => "solid"
                };
                return Attribute(Fo + ("border-" + side), $"{Point(edge.Width)} {kind} {edge.Color ?? "#000000"}");
            }
        }
    }

    private static string Percent(double value) => value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + "%";
}
