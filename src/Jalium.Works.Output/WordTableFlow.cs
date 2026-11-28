using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private const float TableFitTolerance = .01f;

        private float[] WordTableEdges(WordParagraphContext context, TextTable table, TextTableGrid grid, double available, float bodyHeight)
        {
            var widths = ResolveWordTableColumns(context, table, grid, available, bodyHeight);
            var edges = new float[widths.Length + 1];
            for (int column = 0; column < widths.Length; column++) edges[column + 1] = edges[column] + (float)widths[column];
            return edges;
        }

        private WordTableRowFlow[] MeasureWordTableGroup(WordParagraphContext context, TextTable table, TextTableGrid grid,
            float[] edges, int first, float bodyHeight, float ancestorHeaderSpace = 0)
        {
            var rows = new List<WordTableRowFlow>();
            var owners = new Dictionary<(int Row, int Column), WordTableCellFlow>();
            int last = first;
            for (int index = first; index <= last; index++)
            {
                token.ThrowIfCancellationRequested();
                var model = table.Rows[index];
                var row = new WordTableRowFlow(grid.Row(index).Select(slot =>
                {
                    var key = (slot.Range.Top, slot.Range.Left);
                    if (!slot.IsOwner) return owners[key];
                    last = Math.Max(last, slot.Range.Bottom);
                    float x = edges[slot.Range.Left], width = edges[slot.Range.Right + 1] - x;
                    var margins = TextTableMargins.Resolve(slot.Cell.Margins, model.CellMargins, table.CellMargins);
                    var (left, right) = FitTablePadding(margins.Left!.Value, margins.Right!.Value, width - 1);
                    var (top, bottom) = FitTablePadding(margins.Top!.Value, margins.Bottom!.Value, bodyHeight - 34);
                    float innerHeight = Math.Max(1, bodyHeight - top - bottom);
                    float innerWidth = Math.Max(1, width - left - right);
                    var items = WordTableCellItems(context, slot.Cell, model.Header, innerWidth, innerHeight, ancestorHeaderSpace).ToArray();
                    var cell = new WordTableCellFlow(slot.Cell.Id, slot.Range, x, width, FixedPageColor.Parse(slot.Cell.Fill,
                        model.Header ? 0xffe6efe7 : FixedPageColor.White), items, left, right, top, bottom, slot.Cell.VerticalAlignment);
                    owners.Add(key, cell);
                    return cell;
                }).ToArray());
                row.Height = Math.Max(row.Cells.Any(cell => cell.Range.Bottom > cell.Range.Top) ? 18 : 10,
                    row.Cells.Where(cell => cell.Range.Top == cell.Range.Bottom).Select(cell => cell.NaturalHeight).DefaultIfEmpty().Max());
                rows.Add(row);
            }
            // A row-spanning cell shares the measured space of every row it covers.
            foreach (var cell in owners.Values.Where(cell => cell.Range.Bottom > cell.Range.Top))
            {
                float shortfall = cell.NaturalHeight - CellBand(cell);
                if (shortfall <= 0) continue;
                float share = shortfall / (cell.Range.Bottom - cell.Range.Top + 1);
                for (int row = cell.Range.Top; row <= cell.Range.Bottom; row++) rows[row - first].Height += share;
            }
            foreach (var cell in owners.Values.Where(cell => cell.Alignment != TextTableVerticalAlignment.Top))
                cell.LeadingSpace = Math.Max(0, CellBand(cell) - cell.NaturalHeight) * (cell.Alignment == TextTableVerticalAlignment.Center ? .5f : 1);
            return rows.ToArray();

            float CellBand(WordTableCellFlow cell)
            {
                float height = 0;
                for (int row = cell.Range.Top; row <= cell.Range.Bottom; row++) height += rows[row - first].Height;
                return height;
            }
        }

        private IEnumerable<WordTableItem> WordTableCellItems(WordParagraphContext context, TextTableCell cell, bool header,
            float width, float height, float ancestorHeaderSpace)
        {
            foreach (var band in NestedAfter(null)) yield return new(null, band);
            foreach (var paragraph in cell.Paragraphs)
            {
                foreach (var line in LayoutWordParagraph(context, paragraph, width, 10.75f, header, Math.Max(1, height - 24)))
                    yield return new(line, null);
                foreach (var band in NestedAfter(paragraph.Id)) yield return new(null, band);
            }

            IEnumerable<WordNestedBand> NestedAfter(Guid? anchor) => context.Tables.At(cell.Id, anchor).SelectMany(child =>
                MeasureNestedTable(context, child, width, height, ancestorHeaderSpace));
        }

        private IEnumerable<WordNestedBand> MeasureNestedTable(WordParagraphContext context, TextTable table,
            float width, float height, float ancestorHeaderSpace)
        {
            var grid = new TextTableGrid(table);
            var edges = WordTableEdges(context, table, grid, width, height);
            if (context.ContinuousTables)
            {
                foreach (var band in MeasureContinuousTable(context, table, grid, edges, height)) yield return band;
                yield break;
            }
            int headerRows = table.RepeatingHeaderRowCount;
            bool capture = headerRows > 0 && headerRows < table.Rows.Length &&
                !table.VerticalMerges.Any(range => range.Top < headerRows && range.Bottom >= headerRows);
            var header = new List<WordTableBandRow>();
            WordNestedBand? repeat = null;
            float headHeight = 0;
            for (int first = 0; first < table.Rows.Length;)
            {
                float headerSpace = ancestorHeaderSpace + (repeat?.Height ?? 0);
                var group = MeasureWordTableGroup(context, table, grid, edges, first, height, headerSpace);
                bool hasNotes = group.SelectMany(row => row.Cells).Any(cell => cell.Items.Any(item => item.NoteIds().Any()));
                float usable = hasNotes ? height * .65f : height;
                float ideal = group.Sum(row => row.Height);
                if (ideal <= usable + TableFitTolerance)
                {
                    var band = CompleteTableBand(table.Id, group, first);
                    yield return Add(band, first, first + group.Length, complete: true);
                }
                else
                {
                    int segment = 1;
                    for (int index = 0; index < group.Length; index++)
                    {
                        int row = first + index;
                        var parts = group[index].Cells;
                        float remaining = group[index].Height;
                        bool spills;
                        do
                        {
                            var slices = new WordTableCellSlice[parts.Length];
                            // A measured slice can start a physical page later. Leave room for that page's headers in its fit.
                            float bodyLimit = height - headerSpace;
                            float headerAllowance = 0;
                            foreach (var cell in parts)
                            {
                                float capacity = bodyLimit - cell.TopPadding - cell.LeadingSpace;
                                if (cell.Range.Bottom == row) capacity -= cell.BottomPadding;
                                if (PlaceContinuedTable(cell, cell.Offset, capacity) is { } continued)
                                    headerAllowance = Math.Max(headerAllowance, continued.Height - cell.Items[cell.Offset].Height);
                            }
                            float preferred = Math.Min(usable, bodyLimit - headerAllowance);
                            var planned = PlanWordTableRow(parts, slices, row, remaining, preferred, segment, 0, repeatNestedHeaders: false);
                            if (!planned.Progresses && preferred < usable)
                                planned = PlanWordTableRow(parts, slices, row, remaining, usable, segment, 0, repeatNestedHeaders: false);
                            if (!planned.Progresses && usable < height)
                                planned = PlanWordTableRow(parts, slices, row, remaining, height, segment, 0, repeatNestedHeaders: false);
                            if (!planned.Progresses)
                                throw new InvalidDataException("嵌套表格中的一行内容超出可印高度。");
                            spills = planned.Spills;
                            yield return Add(new(table.Id, planned.Height, [new(0, planned.Height, slices)]), row, row + 1, !spills);
                            foreach (var slice in slices) slice.Cell.Advance(slice.End, slice.LeadingSpace, segment, 0);
                            remaining = Math.Max(0, remaining - planned.Height);
                            if (spills) segment++;
                        } while (spills);
                    }
                }
                first += group.Length;
            }

            WordNestedBand Add(WordNestedBand band, int first, int next, bool complete)
            {
                if (first >= headerRows) return band with { RepeatedHeader = repeat };
                if (!capture) return band;
                if (!complete || headHeight + band.Height >= height)
                {
                    capture = false;
                    header.Clear();
                    return band;
                }
                header.AddRange(band.Rows.Select(row => row with { Offset = row.Offset + headHeight }));
                headHeight += band.Height;
                if (next == headerRows) repeat = new(table.Id, headHeight, header.ToArray());
                return band;
            }
        }

        private IEnumerable<WordNestedBand> MeasureContinuousTable(WordParagraphContext context, TextTable table, TextTableGrid grid,
            float[] edges, float height)
        {
            for (int first = 0; first < table.Rows.Length;)
            {
                var group = MeasureWordTableGroup(context, table, grid, edges, first, height);
                yield return CompleteTableBand(table.Id, group, first);
                first += group.Length;
            }
        }

        private static WordNestedBand CompleteTableBand(Guid table, WordTableRowFlow[] group, int first)
        {
            var offsets = new float[group.Length + 1];
            for (int index = 0; index < group.Length; index++) offsets[index + 1] = offsets[index] + group[index].Height;
            var rows = new WordTableBandRow[group.Length];
            for (int index = 0; index < group.Length; index++)
            {
                int row = first + index;
                var cells = group[index].Cells.Where(cell => cell.Range.Top == row).Select(cell => new WordTableCellSlice(cell,
                    0, cell.Items.Length, cell.TopPadding + cell.LeadingSpace, cell.LeadingSpace, true, true,
                    offsets[cell.Range.Bottom - first + 1] - offsets[index])).ToArray();
                rows[index] = new(offsets[index], group[index].Height, cells);
            }
            return new(table, offsets[^1], rows);
        }

        private static (float Height, bool Spills, bool Progresses) PlanWordTableRow(WordTableCellFlow[] parts, WordTableCellSlice[] slices,
            int row, float remaining, float available, int page, int column, bool repeatNestedHeaders)
        {
            if (available < 1) return default;
            float nominal = Math.Min(available, remaining);
            float height = nominal;
            bool spills = nominal + TableFitTolerance < remaining, progress = false, waiting = false;
            for (int index = 0; index < parts.Length; index++)
            {
                var cell = parts[index];
                bool topEdge = cell.Page != page || cell.Column != column;
                bool last = cell.Range.Bottom == row;
                float topPad = topEdge ? cell.TopPadding : 0;
                float bottomPad = last ? cell.BottomPadding : 0;
                float capacity = Math.Max(0, (last ? available : nominal) - topPad - bottomPad);
                float gap = Math.Min(cell.LeadingSpace, capacity);
                int end = cell.Offset;
                var continued = repeatNestedHeaders && cell.Page != page ? PlaceContinuedTable(cell, end, capacity - gap) : null;
                float used = gap;
                if (continued is not null)
                {
                    used += continued.Height;
                    end++;
                }
                while (end < cell.Items.Length && used + cell.Items[end].Height <= capacity + TableFitTolerance)
                    used += cell.Items[end++].Height;
                waiting |= last && end < cell.Items.Length;
                progress |= end > cell.Offset || gap > TableFitTolerance;
                height = Math.Max(height, topPad + used + bottomPad);
                slices[index] = new(cell, cell.Offset, end, topPad + gap, gap, topEdge, last, ContinuedTable: continued);
            }
            spills |= waiting;
            if (spills)
                for (int index = 0; index < slices.Length; index++) slices[index] = slices[index] with { BottomEdge = true };
            return (Math.Min(available, height), spills, progress || !waiting && nominal > TableFitTolerance);
        }

        private static WordNestedBand? PlaceContinuedTable(WordTableCellFlow cell, int start, float capacity)
        {
            if (start == 0 || start >= cell.Items.Length || cell.Items[start].Band is not { } band ||
                cell.Items[start - 1].Band?.Table != band.Table || capacity - band.Height <= TableFitTolerance) return null;

            float extra = capacity - band.Height;
            WordNestedBand? header = band.RepeatedHeader is { } repeated && repeated.Height <= extra + TableFitTolerance ? repeated : null;
            float headerHeight = header?.Height ?? 0;
            var rows = band.Rows;
            float rowGrowth = 0;
            // A partial band holds one row. Complete bands start with new cells, so their descendants cannot be continuations.
            if (rows.Length == 1 && extra - headerHeight > TableFitTolerance)
            {
                var row = rows[0];
                WordTableCellSlice[]? expanded = null;
                for (int index = 0; index < row.Cells.Length; index++)
                {
                    var slice = row.Cells[index];
                    if (slice.Start == slice.End) continue;
                    float original = slice.Cell.Items[slice.Start].Height;
                    var nested = PlaceContinuedTable(slice.Cell, slice.Start, original + extra - headerHeight);
                    if (nested is null) continue;
                    expanded ??= (WordTableCellSlice[])row.Cells.Clone();
                    expanded[index] = slice with { ContinuedTable = nested };
                    rowGrowth = Math.Max(rowGrowth, nested.Height - original);
                }
                if (expanded is not null) rows = [row with { Height = row.Height + rowGrowth, Cells = expanded }];
            }
            if (header is null && rowGrowth == 0) return null;
            return band with { Height = band.Height + headerHeight + rowGrowth, Rows = rows, PageHeader = header };
        }

        private static (float Before, float After) FitTablePadding(double before, double after, float available)
        {
            double total = before + after;
            double factor = total == 0 ? 1 : Math.Min(1, Math.Max(0, available) / total);
            return ((float)(before * factor), (float)(after * factor));
        }

        private readonly record struct WordTableItem(ParagraphLine? Line, WordNestedBand? Band)
        {
            internal float Height => Line?.Height ?? Band!.Height;
            internal IEnumerable<Guid> NoteIds() => Line is { } line ? line.Body.Spans.Select(span => span.NoteId).OfType<Guid>() :
                Band!.Rows.SelectMany(row => row.Cells).SelectMany(slice => slice.Cell.Items.Skip(slice.Start).Take(slice.End - slice.Start))
                    .SelectMany(item => item.NoteIds());
        }

        private sealed record WordNestedBand(Guid Table, float Height, WordTableBandRow[] Rows, WordNestedBand? RepeatedHeader = null,
            WordNestedBand? PageHeader = null);
        private readonly record struct WordTableBandRow(float Offset, float Height, WordTableCellSlice[] Cells);
    }
}
