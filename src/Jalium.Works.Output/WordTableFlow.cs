using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private const float TableFitTolerance = .01f;

        private WordTableRowPagination[] ResolveWordTablePagination(WordParagraphContext context, TextTable table, TextTableGrid grid)
        {
            var appearance = context.TableStyles.ForTable(table);
            var result = new WordTableRowPagination[table.Rows.Length];
            for (int row = result.Length - 1; row >= 0; row--)
            {
                token.ThrowIfCancellationRequested();
                var rules = TextParagraphPagination.ForTableRow(context.Styles, appearance, grid.Row(row).First());
                // An explicit break takes priority over a keep request on the preceding row.
                int through = rules.KeepWithNext == true && row + 1 < result.Length && !result[row + 1].BreakBefore
                    ? result[row + 1].KeepThrough : row;
                result[row] = new(rules.PageBreakBefore == true, through);
            }
            return result;
        }

        private readonly record struct WordTableRowPagination(bool BreakBefore, int KeepThrough);

        private float? MeasureWordRowRun(Guid table, WordTableGroup current, int first, int last, float available,
            Func<int, WordTableGroup> measureGroup, HashSet<Guid>? notes)
        {
            float height = 0;
            while (first <= last)
            {
                token.ThrowIfCancellationRequested();
                int offset = first - current.First;
                int end = Math.Min(current.Rows.Length, last - current.First + 1);
                for (int index = offset; index < end; index++)
                {
                    height += current.Rows[index].Height;
                    if (height > available + TableFitTolerance) return null;
                }
                if (notes is not null)
                {
                    var band = CompleteTableBand(table, current);
                    for (int index = offset; index < end; index++)
                        notes.UnionWith(WordTableNotes(band.Rows[index].Cells));
                }
                first = current.First + end;
                if (first <= last) current = measureGroup(first);
            }
            return height;
        }

        private float[] WordTableEdges(WordParagraphContext context, TextTable table, TextTableGrid grid, double available, float bodyHeight)
        {
            var widths = ResolveWordTableColumns(context, table, grid, available, bodyHeight);
            var edges = new float[widths.Length + 1];
            for (int column = 0; column < widths.Length; column++) edges[column + 1] = edges[column] + (float)widths[column];
            return edges;
        }

        private WordTableRowFlow[] MeasureWordTableGroup(WordParagraphContext context, TextTable table, TextTableGrid grid,
            float[] edges, int first, float bodyHeight, int headerRows = 0)
        {
            var rows = new List<WordTableRowFlow>();
            var owners = new Dictionary<(int Row, int Column), WordTableCellFlow>();
            var tableStyle = context.TableStyles.ForTable(table);
            var borderGrid = context.Borders(table, grid, tableStyle);
            int last = Math.Max(first, headerRows - 1);
            for (int index = first; index <= last; index++)
            {
                token.ThrowIfCancellationRequested();
                var model = table.Rows[index];
                var slots = grid.Row(index);
                var row = new WordTableRowFlow(index, tableStyle.KeepsRowTogether(slots.First()), slots.Select(slot =>
                {
                    var key = (slot.Range.Top, slot.Range.Left);
                    if (!slot.IsOwner) return owners[key];
                    last = Math.Max(last, slot.Range.Bottom);
                    float x = edges[slot.Range.Left], width = edges[slot.Range.Right + 1] - x;
                    var margins = context.Margins(table, slot, borderGrid);
                    var (left, right) = FitTablePadding(margins.Left!.Value, margins.Right!.Value, width - 1);
                    var (top, bottom) = FitTablePadding(margins.Top!.Value, margins.Bottom!.Value, bodyHeight - 34);
                    float innerHeight = Math.Max(1, bodyHeight - top - bottom);
                    float innerWidth = Math.Max(1, width - left - right);
                    var appearance = tableStyle.Resolve(slot);
                    var items = WordTableCellItems(context, slot.Cell, model.Header, innerWidth, innerHeight, appearance.Text).ToArray();
                    uint fill = appearance.Fill == TextTableStyleResolver.AutoFill ? 0 : FixedPageColor.Parse(appearance.Fill, FixedPageColor.White);
                    var cell = new WordTableCellFlow(slot.Cell.Id, slot.Range, x, width, fill, items,
                        left, right, top, bottom, slot.Cell.VerticalAlignment, edges, borderGrid);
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
            float width, float height, TextStyleProperties? style)
        {
            foreach (var child in NestedAfter(null)) yield return new(null, child);
            foreach (var paragraph in cell.Paragraphs)
            {
                var format = TextStyleResolver.Layout(paragraph, context.Styles.ForParagraph(paragraph, style),
                    context.Numbering.GetValueOrDefault(paragraph.Id));
                using (var lines = LayoutWordParagraph(context, paragraph, width, 10.75f, header, Math.Max(1, height - 24), tableStyle: style).GetEnumerator())
                {
                    bool first = true, more = lines.MoveNext();
                    while (more)
                    {
                        var line = lines.Current;
                        more = lines.MoveNext();
                        yield return new(line with
                        {
                            Before = first ? (float)(format.SpaceBefore ?? 0) : 0,
                            After = more ? 0 : (float)(format.SpaceAfter ?? 0)
                        }, null);
                        first = false;
                    }
                }
                foreach (var child in NestedAfter(paragraph.Id)) yield return new(null, child);
            }

            IEnumerable<WordNestedTable> NestedAfter(Guid? anchor) => context.Tables.At(cell.Id, anchor).Select(child =>
            {
                var grid = new TextTableGrid(child);
                var edges = WordTableEdges(context, child, grid, width, height);
                int headerRows = RepeatableWordTableRows(child, grid);
                return new WordNestedTable(child.Id, headerRows,
                    MeasureWordTableGroups(context, child, grid, edges, height, headerRows).ToArray());
            });
        }

        private IEnumerable<WordTableGroup> MeasureWordTableGroups(WordParagraphContext context, TextTable table, TextTableGrid grid,
            float[] edges, float height, int headerRows = 0)
        {
            for (int first = 0; first < table.Rows.Length;)
            {
                var rows = MeasureWordTableGroup(context, table, grid, edges, first, height, headerRows);
                yield return new(first, rows);
                first += rows.Length;
            }
        }

        private static int RepeatableWordTableRows(TextTable table, TextTableGrid grid)
        {
            int count = table.RepeatingHeaderRowCount;
            // Include every row sharing a vertically merged cell with the repeated block.
            while (count > 0 && count < table.Rows.Length)
            {
                int end = grid.Row(count - 1).Max(slot => slot.Range.Bottom + 1);
                if (end == count) return count;
                count = end;
            }
            return 0;
        }

        private static bool WholeWordTableHeaderFits(WordTableGroup group, int headerRows, float height) =>
            group.First == 0 && group.Rows.Length == headerRows && group.Height <= height + TableFitTolerance;

        private static WordNestedBand CompleteTableBand(Guid table, WordTableGroup group)
        {
            var offsets = new float[group.Rows.Length + 1];
            for (int index = 0; index < group.Rows.Length; index++) offsets[index + 1] = offsets[index] + group.Rows[index].Height;
            var rowsGeometry = new WordTableRowsGeometry(group.First, offsets);
            var rows = new WordTableBandRow[group.Rows.Length];
            for (int index = 0; index < group.Rows.Length; index++)
            {
                var row = group.Rows[index];
                var cells = row.Cells.Where(cell => cell.Range.Top == row.Index).Select(cell => new WordTableCellSlice(cell,
                    cell.Items.Select(item => new WordTablePlacement(item.Line, item.Table?.Complete())).ToArray(),
                    cell.TopPadding + cell.LeadingSpace, true, true, default, row.Index, rowsGeometry)).ToArray();
                rows[index] = new(offsets[index], row.Height, cells);
            }
            return new(table, offsets[^1], rows);
        }

        private WordTableRowPlan? PlanWordTableRow(WordTableRowFlow row, WordTableCellCursor[]? cursors,
            float remaining, bool continued, WordTableRoom room, out bool needsHeaderSpace)
        {
            needsHeaderSpace = false;
            if (room.Available < 1) return null;
            float whole = WholeWordTableRow(row, cursors, remaining, room);
            if (!continued && whole > room.Available + TableFitTolerance && row.KeepTogether)
            {
                needsHeaderSpace = room.AtStart && whole <= room.Available + room.HeaderSpace + TableFitTolerance;
                if (!room.AtStart || needsHeaderSpace) return null;
            }

            float nominal = Math.Min(room.Available, remaining);
            float availableWithoutHeaders = room.Available + room.HeaderSpace;
            float height = nominal;
            bool progress = false, waiting = false;
            var slices = new WordTableCellSlice[row.Cells.Length];
            for (int index = 0; index < slices.Length; index++)
            {
                var cell = row.Cells[index];
                var cursor = cursors?[index] ?? cell.Start;
                bool topEdge = !cursor.InColumn(room);
                bool last = cell.Range.Bottom == row.Index;
                float topPad = topEdge ? cell.TopPadding : 0;
                float bottomPad = last ? cell.BottomPadding : 0;
                float capacity = Math.Max(0, (last ? room.Available : nominal) - topPad - bottomPad);
                float undecorated = Math.Max(0, (last ? availableWithoutHeaders : Math.Min(availableWithoutHeaders, remaining)) - topPad - bottomPad);
                float gap = Math.Min(cursor.LeadingSpace, capacity);
                float used = gap;
                int next = cursor.NextItem;
                var resume = cursor.Nested;
                var items = new List<WordTablePlacement>();
                while (next < cell.Items.Length)
                {
                    var item = cell.Items[next];
                    if (item.Line is { } line)
                    {
                        if (used + line.Height > capacity + TableFitTolerance) break;
                        items.Add(new(line, null));
                        used += line.Height;
                    }
                    else
                    {
                        var nested = PlanNestedWordTable(item.Table!, resume, room with
                        {
                            Available = capacity - used,
                            FullHeight = room.FullHeight - cell.TopPadding - cell.BottomPadding,
                            AtStart = room.AtStart && used <= TableFitTolerance,
                            HeaderSpace = undecorated - capacity
                        });
                        if (nested.NeedsHeaderSpace)
                        {
                            needsHeaderSpace = true;
                            return null;
                        }
                        if (nested.Band is not { } band) break;
                        items.Add(new(null, band));
                        used += band.Height;
                        resume = nested.Next;
                        if (resume is not null) break;
                    }
                    next++;
                }
                waiting |= last && next < cell.Items.Length;
                progress |= items.Count > 0 || gap > TableFitTolerance;
                height = Math.Max(height, topPad + used + bottomPad);
                slices[index] = new(cell, items.ToArray(), topPad + gap, topEdge, last,
                    new(next, cursor.LeadingSpace - gap, room.Page, room.Column, resume), row.Index);
            }
            if (!progress && (waiting || nominal <= TableFitTolerance)) return null;
            bool spills = waiting || nominal + TableFitTolerance < remaining;
            if (spills)
                for (int index = 0; index < slices.Length; index++) slices[index] = slices[index] with { BottomEdge = true };
            height = Math.Min(room.Available, height);
            return new(height, Math.Max(0, remaining - height), spills, slices);
        }

        private WordNestedPage PlanNestedWordTable(WordNestedTable table, WordNestedCursor? prior, WordTableRoom room)
        {
            if (room.Available < 1) return default;
            var repeated = prior is { Header: { } candidate } && prior.Page != room.Page && candidate.Height < room.Available ? candidate : null;
            // Trial fragments leave the previous cursor available for an optional header or a footnote retry.
            var page = Plan(repeated);
            return repeated is not null && page.Band is null ? Plan(null) : page;

            WordNestedPage Plan(WordNestedBand? pageHeader)
            {
                float headerHeight = pageHeader?.Height ?? 0;
                int groupIndex = prior?.Group ?? 0, rowIndex = prior?.Row ?? 0;
                var cursors = prior?.Cells;
                bool continued = prior?.Continued == true;
                float remaining = prior?.Remaining ?? table.Groups[groupIndex].Rows[rowIndex].Height;
                var header = prior?.Header;
                var rows = new List<WordTableBandRow>();
                float used = 0;
                while (groupIndex < table.Groups.Length)
                {
                    token.ThrowIfCancellationRequested();
                    var group = table.Groups[groupIndex];
                    float available = room.Available - headerHeight - used;
                    if (prior is null && rowIndex == 0 && WholeWordTableHeaderFits(group, table.HeaderRows, room.FullHeight) &&
                        group.Height > available + TableFitTolerance)
                    {
                        if (!room.AtStart) break;
                        if (group.Height <= available + room.HeaderSpace + TableFitTolerance) return new(null, null, true);
                    }
                    if (rowIndex == 0 && !continued && group.Height <= available + TableFitTolerance)
                    {
                        var band = CompleteTableBand(table.Id, group);
                        foreach (var bandRow in band.Rows) rows.Add(bandRow with { Offset = used + bandRow.Offset });
                        used += band.Height;
                        rowIndex = group.Rows.Length;
                    }
                    else
                    {
                        var row = group.Rows[rowIndex];
                        var plan = PlanWordTableRow(row, cursors, remaining, continued, room with
                        {
                            Available = available,
                            AtStart = room.AtStart && used <= TableFitTolerance,
                            HeaderSpace = room.HeaderSpace + headerHeight
                        }, out bool needsHeaderSpace);
                        if (needsHeaderSpace) return new(null, null, true);
                        if (plan is null) break;
                        rows.Add(new(used, plan.Height, plan.Cells));
                        used += plan.Height;
                        if (plan.Spills)
                        {
                            cursors = plan.Cells.Select(slice => slice.Next).ToArray();
                            remaining = plan.Remaining;
                            continued = true;
                            break;
                        }
                        rowIndex++;
                        cursors = rowIndex < group.Rows.Length ? ContinueWordTableCells(group.Rows[rowIndex], plan.Cells) : null;
                    }
                    if (prior is null && group.First + rowIndex == table.HeaderRows)
                        header = new(table.Id, used, rows.ToArray());
                    continued = false;
                    if (rowIndex == group.Rows.Length)
                    {
                        groupIndex++;
                        rowIndex = 0;
                        cursors = null;
                    }
                    if (groupIndex < table.Groups.Length) remaining = table.Groups[groupIndex].Rows[rowIndex].Height;
                }
                if (rows.Count == 0) return default;
                WordNestedCursor? next = null;
                if (groupIndex < table.Groups.Length)
                {
                    var row = table.Groups[groupIndex].Rows[rowIndex];
                    float heightLeft = WholeWordTableRow(row, cursors, remaining, room with { Column = -1 }) + table.TailHeights[row.Index + 1];
                    next = new(groupIndex, rowIndex, remaining, cursors, continued, heightLeft, room.Page, header);
                }
                return new(new(table.Id, used + headerHeight, rows.ToArray(), pageHeader), next, false);
            }
        }

        private static float WholeWordTableRow(WordTableRowFlow row, WordTableCellCursor[]? cursors, float remaining, WordTableRoom room)
        {
            float whole = remaining;
            for (int index = 0; index < row.Cells.Length; index++)
            {
                var cell = row.Cells[index];
                if (cell.Range.Bottom != row.Index) continue;
                var cursor = cursors?[index] ?? cell.Start;
                float padding = cell.BottomPadding + (cursor.InColumn(room) ? 0 : cell.TopPadding);
                whole = Math.Max(whole, cell.HeightLeft(cursor) + cursor.LeadingSpace + padding);
            }
            return whole;
        }

        private static WordTableCellCursor[]? ContinueWordTableCells(WordTableRowFlow row, WordTableCellSlice[] previous)
        {
            if (row.Cells.All(cell => cell.Range.Top == row.Index)) return null;
            var cursors = new WordTableCellCursor[row.Cells.Length];
            int source = 0;
            for (int index = 0; index < cursors.Length; index++)
            {
                var cell = row.Cells[index];
                if (cell.Range.Top == row.Index)
                {
                    cursors[index] = cell.Start;
                    continue;
                }
                while (previous[source].Cell.Range.Left < cell.Range.Left) source++;
                cursors[index] = previous[source].Next;
            }
            return cursors;
        }

        private static (float Before, float After) FitTablePadding(double before, double after, float available)
        {
            double total = before + after;
            double factor = total == 0 ? 1 : Math.Min(1, Math.Max(0, available) / total);
            return ((float)(before * factor), (float)(after * factor));
        }

        private static float[] WordTableTailHeights(IEnumerable<float> heights)
        {
            float[] tails = [.. heights, 0];
            for (int index = tails.Length - 2; index >= 0; index--) tails[index] += tails[index + 1];
            return tails;
        }

        private sealed class WordTableRowFlow(int index, bool keepTogether, WordTableCellFlow[] cells)
        {
            internal int Index { get; } = index;
            internal bool KeepTogether { get; } = keepTogether;
            internal WordTableCellFlow[] Cells { get; } = cells;
            internal float Height { get; set; }
        }

        private sealed record WordTableGroup(int First, WordTableRowFlow[] Rows)
        {
            internal float Height { get; } = Rows.Sum(row => row.Height);
        }

        private sealed class WordTableCellFlow(Guid cellId, CellRange range, float x, float width, uint fill, WordTableItem[] items,
            float leftPadding, float rightPadding, float topPadding, float bottomPadding, TextTableVerticalAlignment alignment,
            float[] columnEdges, TextTableBorderGrid? borderGrid)
        {
            private readonly float[] _tails = WordTableTailHeights(items.Select(item => item.Height));
            internal Guid CellId { get; } = cellId;
            internal CellRange Range { get; } = range;
            internal float X { get; } = x;
            internal float Width { get; } = width;
            internal uint Fill { get; } = fill;
            internal WordTableItem[] Items { get; } = items;
            internal float LeftPadding { get; } = leftPadding;
            internal float TopPadding { get; } = topPadding;
            internal float BottomPadding { get; } = bottomPadding;
            internal float TextWidth { get; } = Math.Max(1, width - leftPadding - rightPadding);
            internal TextTableVerticalAlignment Alignment { get; } = alignment;
            internal float[] ColumnEdges { get; } = columnEdges;
            internal TextTableBorderGrid? BorderGrid { get; } = borderGrid;
            internal float LeadingSpace { get; set; }
            internal float NaturalHeight => _tails[0] + TopPadding + BottomPadding;
            internal WordTableCellCursor Start => new(0, LeadingSpace, 0, 0, null);

            internal float HeightLeft(WordTableCellCursor cursor) => cursor.Nested is { } nested
                ? _tails[cursor.NextItem + 1] + nested.HeightLeft : _tails[cursor.NextItem];
        }

        private sealed class WordNestedTable(Guid id, int headerRows, WordTableGroup[] groups)
        {
            internal Guid Id { get; } = id;
            internal int HeaderRows { get; } = headerRows;
            internal WordTableGroup[] Groups { get; } = groups;
            internal float[] TailHeights { get; } = WordTableTailHeights(groups.SelectMany(group => group.Rows).Select(row => row.Height));

            internal WordNestedBand Complete()
            {
                var rows = new List<WordTableBandRow>();
                float height = 0;
                foreach (var group in Groups)
                {
                    var band = CompleteTableBand(Id, group);
                    foreach (var row in band.Rows) rows.Add(row with { Offset = height + row.Offset });
                    height += band.Height;
                }
                return new(Id, height, rows.ToArray());
            }
        }

        private readonly record struct WordTableRoom(float Available, float FullHeight, int Page, int Column, bool AtStart, float HeaderSpace);
        private readonly record struct WordTableCellCursor(int NextItem, float LeadingSpace, int Page, int Column, WordNestedCursor? Nested)
        {
            internal bool InColumn(WordTableRoom room) => Page == room.Page && Column == room.Column;
        }

        private sealed record WordNestedCursor(int Group, int Row, float Remaining, WordTableCellCursor[]? Cells, bool Continued,
            float HeightLeft, int Page, WordNestedBand? Header);
        private readonly record struct WordNestedPage(WordNestedBand? Band, WordNestedCursor? Next, bool NeedsHeaderSpace);
        private sealed record WordTableRowPlan(float Height, float Remaining, bool Spills, WordTableCellSlice[] Cells);
        private sealed record WordTableRowsGeometry(int First, float[] Offsets)
        {
            internal float Distance(int from, int to) => Offsets[to - First] - Offsets[from - First];
        }

        private readonly record struct WordTableCellSlice(WordTableCellFlow Cell, WordTablePlacement[] Items, float TextOffset,
            bool TopEdge, bool BottomEdge, WordTableCellCursor Next, int Row, WordTableRowsGeometry? CompleteRows = null)
        {
            internal float? Height => CompleteRows?.Distance(Row, Cell.Range.Bottom + 1);
        }
        private readonly record struct WordTableItem(ParagraphLine? Line, WordNestedTable? Table)
        {
            internal float Height => Line?.Height ?? Table!.TailHeights[0];
        }

        private readonly record struct WordTablePlacement(ParagraphLine? Line, WordNestedBand? Band)
        {
            internal float Height => Line?.Height ?? Band!.Height;
            internal IEnumerable<Guid> NoteIds() => Line is { } line ? line.Body.Spans.Select(span => span.NoteId).OfType<Guid>() :
                Band!.Rows.SelectMany(row => WordTableNotes(row.Cells));
        }

        private static IEnumerable<Guid> WordTableNotes(WordTableCellSlice[] slices) =>
            slices.SelectMany(slice => slice.Items).SelectMany(item => item.NoteIds());

        private sealed record WordNestedBand(Guid Table, float Height, WordTableBandRow[] Rows, WordNestedBand? PageHeader = null);
        private readonly record struct WordTableBandRow(float Offset, float Height, WordTableCellSlice[] Cells);
    }
}
