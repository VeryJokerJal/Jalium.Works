namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Writer
    {
        private void WriteTable(TextTable table, int depth)
        {
            int tableIndex = _tableIndex++;
            Identity("table:" + tableIndex, table.Id);
            var grid = new TextTableGrid(table);
            var appearance = new TextTableStyleResolver(_document.TableStyles).ForTable(table);
            var rightEdges = new int[table.ColumnWidths.Length];
            for (int column = 0; column < rightEdges.Length; column++)
                rightEdges[column] = (column == 0 ? 0 : rightEdges[column - 1]) + Twips(table.ColumnWidths[column]);
            for (int index = 0; index < table.Rows.Length; index++)
            {
                _token.ThrowIfCancellationRequested();
                var row = table.Rows[index];
                var cells = grid.Row(index).ToArray();
                bool last = index == table.Rows.Length - 1;
                Identity($"table:{tableIndex}:row:{index}", row.Id);
                if (depth == 1) Definition();
                foreach (var slot in cells)
                {
                    var cell = slot.Cell;
                    Identity($"table:{tableIndex}:row:{index}:cell:{slot.Index}", cell.Id);
                    WriteFlow(cell.Paragraphs, cell.Id, depth);
                    InTable(depth);
                    Word(_output, depth == 1 ? "cell" : "nestcell");
                    if (depth > 1) _output.Append(@"{\nonesttables\par}");
                }
                if (depth > 1) _output.Append(@"{\*\nesttableprops ");
                Definition();
                Word(_output, depth == 1 ? "row" : "nestrow");
                if (depth > 1) _output.Append('}');
                CheckSize();

                void Definition()
                {
                    Word(_output, "trowd");
                    Word(_output, "trgaph", 0);
                    Word(_output, "trleft", 0);
                    if (last) Word(_output, "lastrow");
                    if (row.Header) Word(_output, "trhdr");
                    Flag("trkeep", row.KeepTogether);
                    if (table.Layout == TextTableLayout.AutoFit) Word(_output, "trautofit", 1);
                    WriteWidth(table.PreferredWidth, "tr");
                    WriteMargins(row.CellMargins ?? table.CellMargins, "trpadd");
                    WriteBorders(TextTableBorders.Cascade(appearance.DirectTableBorders, row.Borders), "trbrdr");
                    foreach (var slot in cells)
                    {
                        var cell = slot.Cell;
                        if (slot.Range.Bottom != slot.Range.Top) Word(_output, slot.IsOwner ? "clvmgf" : "clvmrg");
                        Word(_output, cell.VerticalAlignment switch
                        {
                            TextTableVerticalAlignment.Center => "clvertalc", TextTableVerticalAlignment.Bottom => "clvertalb",
                            _ => "clvertalt"
                        });
                        if (ColorIndex(appearance.Resolve(slot).Fill) is { } fill) Word(_output, "clcbpat", fill);
                        WriteMargins(cell.Margins, "clpad");
                        WriteWidth(cell.PreferredWidth, "cl");
                        WriteBorders(cell.Borders, "clbrdr");
                        Word(_output, "cellx", rightEdges[slot.Range.Right]);
                    }
                }
            }
        }

        private void WriteMargins(TextTableMargins? margins, string prefix)
        {
            if (margins is null) return;
            Side("l", margins.Left);
            Side("t", margins.Top);
            Side("r", margins.Right);
            Side("b", margins.Bottom);

            void Side(string edge, double? points)
            {
                if (points is null) return;
                Measure(prefix + edge, points);
                Word(_output, prefix + "f" + edge, 3);
            }
        }

        private void WriteWidth(TextTablePreferredWidth? width, string prefix)
        {
            if (width is null) return;
            Word(_output, prefix + "ftsWidth", width.Unit switch
            {
                TextTableWidthUnit.Percent => 2, TextTableWidthUnit.Points => 3, _ => 0
            });
            if (width.Unit == TextTableWidthUnit.Points) Measure(prefix + "wWidth", width.Value);
            else if (width.Unit == TextTableWidthUnit.Percent)
                Word(_output, prefix + "wWidth", (int)Math.Round(width.Value * 50, MidpointRounding.AwayFromZero));
        }

        private void WriteBorders(TextTableBorders? borders, string prefix)
        {
            if (borders is null) return;
            foreach (var edge in TextTableBorders.EdgeOrder)
            {
                if (borders[edge] is not { } border) continue;
                string? side = edge switch
                {
                    TextTableBorderEdges.Top => "t", TextTableBorderEdges.Left => "l",
                    TextTableBorderEdges.Bottom => "b", TextTableBorderEdges.Right => "r",
                    TextTableBorderEdges.InsideHorizontal when prefix == "trbrdr" => "h",
                    TextTableBorderEdges.InsideVertical when prefix == "trbrdr" => "v",
                    TextTableBorderEdges.DiagonalDown => "dgl", TextTableBorderEdges.DiagonalUp => "dgr", _ => null
                };
                if (side is null) continue;
                Word(_output, prefix + side);
                Word(_output, BorderCode(border.Style));
                if (border.Visible) Measure("brdrw", border.Width);
                if (ColorIndex(border.Color) is { } color) Word(_output, "brdrcf", color);
            }
        }
    }

    private static string BorderCode(TextTableBorderStyle style) => style switch
    {
        TextTableBorderStyle.Nil => "brdrnil", TextTableBorderStyle.None => "brdrnone",
        TextTableBorderStyle.Thick => "brdrth", TextTableBorderStyle.Double => "brdrdb", TextTableBorderStyle.Dotted => "brdrdot",
        TextTableBorderStyle.Dashed => "brdrdash", TextTableBorderStyle.DotDash => "brdrdashd", TextTableBorderStyle.DotDotDash => "brdrdashdd",
        TextTableBorderStyle.Triple => "brdrtriple", TextTableBorderStyle.Wave => "brdrwavy", TextTableBorderStyle.DoubleWave => "brdrwavydb",
        TextTableBorderStyle.DashSmallGap => "brdrdashsm", TextTableBorderStyle.DashDotStroked => "brdrdashdotstr",
        TextTableBorderStyle.ThreeDEmboss => "brdremboss", TextTableBorderStyle.ThreeDEngrave => "brdrengrave",
        TextTableBorderStyle.Outset => "brdroutset", TextTableBorderStyle.Inset => "brdrinset",
        TextTableBorderStyle.ThinThickSmallGap => "brdrtnthsg", TextTableBorderStyle.ThickThinSmallGap => "brdrthtnsg",
        TextTableBorderStyle.ThinThickThinSmallGap => "brdrtnthtnsg", TextTableBorderStyle.ThinThickMediumGap => "brdrtnthmg",
        TextTableBorderStyle.ThickThinMediumGap => "brdrthtnmg", TextTableBorderStyle.ThinThickThinMediumGap => "brdrtnthtnmg",
        TextTableBorderStyle.ThinThickLargeGap => "brdrtnthlg", TextTableBorderStyle.ThickThinLargeGap => "brdrthtnlg",
        TextTableBorderStyle.ThinThickThinLargeGap => "brdrtnthtnlg", _ => "brdrs"
    };
}
