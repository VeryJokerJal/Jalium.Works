using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class BinaryWord
{
    private sealed partial class Reader
    {
        private const int MaximumColumns = 63;
        private readonly List<PendingTable> _openTables = [];
        private readonly HashSet<Guid> _nestedOwners = [];
        private readonly HashSet<Guid> _bookmarkedParagraphs = [];
        private int _tableIndex, _rowIndex, _cellIndex;

        private static int TableDepth(ImmutableArray<Property> properties)
        {
            var explicitDepth = Find(properties, 0x6649);
            int depth = explicitDepth.Code == 0 ? 0 : explicitDepth.Signed;
            if (depth is < 0 or > TextTableHierarchy.MaximumDepth) throw Invalid("表格嵌套层级");
            return depth == 0 && Flag(properties, 0x2416) ? 1 : depth;
        }

        private PendingTable TableAt(int depth)
        {
            FinishTables(depth);
            while (_openTables.Count < depth)
            {
                if (_tableIndex >= TextTableHierarchy.MaximumTables) throw Invalid("表格数量");
                var parent = _openTables.LastOrDefault();
                var cell = parent is not null ? OpenCell(parent) : null;
                if (cell is not null) _nestedOwners.Add(cell.Id);
                Guid? anchor = cell is null ? _paragraphs.LastOrDefault()?.Id : cell.Paragraphs.LastOrDefault()?.Id;
                _openTables.Add(new(Id("table", _tableIndex++), anchor, cell?.Id));
            }
            return _openTables[^1];
        }

        private TextTableCell ExportCell(PendingCell cell)
        {
            return new(cell.Id, cell.Paragraphs.Count == 0
                ? [new TextParagraph(StableIds.From(cell.Id.ToString("N"), "empty"), [new TextRun("")])]
                : [.. cell.Paragraphs]);
        }

        private PendingCell OpenCell(PendingTable table) => table.Cell ??= new(Id("cell", _cellIndex++));

        private void AddCellParagraph(int depth, TextParagraph paragraph, bool endCell)
        {
            var table = TableAt(depth);
            OpenCell(table).Paragraphs.Add(paragraph);
            if (endCell) CloseCell(table);
        }

        private void CloseCell(PendingTable table)
        {
            if (table.Cells.Count == MaximumColumns) throw Invalid("表格列数");
            table.Cells.Add(ExportCell(OpenCell(table)));
            table.Cell = null;
        }

        private void EndTableRow(int depth, ImmutableArray<Property> properties)
        {
            var table = TableAt(depth);
            CompleteRow(table, properties);
        }

        private void CompleteRow(PendingTable table, ImmutableArray<Property> properties)
        {
            if (table.Rows.Count >= 10_000) throw Invalid("表格行数");
            if (table.Cell is not null || table.Cells.Count == 0) CloseCell(table);
            var definition = Find(properties, 0xd608).Data.Span;
            int columns = definition.IsEmpty ? table.Cells.Count : definition[0];
            if (columns is 0 or > MaximumColumns) throw Invalid("表格列定义");
            int definedBoundaries = 1 + (columns + 1) * 2;
            if (!definition.IsEmpty && definition.Length < definedBoundaries) throw Invalid("表格列位置");
            int cells = Math.Max(columns, table.Cells.Count);
            var positions = new int[cells + 1];
            var cellFormats = new ushort[cells];
            int left = definition.IsEmpty ? 0 : I16(definition, 1);
            for (int i = 1; i <= cells; i++)
            {
                int edge = !definition.IsEmpty && i <= columns ? I16(definition, 1 + i * 2) - left : positions[i - 1] + 1440;
                positions[i] = Math.Max(edge, positions[i - 1] + 20);
            }
            if (definition.IsEmpty || columns != table.Cells.Count)
                Loss("DOC-TABLE-GEOMETRY", "表格", "缺少列定义的单元格按正文顺序补齐。");
            while (table.Cells.Count < cells) CloseCell(table);
            for (int index = 0; index < cells; index++)
            {
                int at = definedBoundaries + index * 20;
                var cell = table.Cells[index];
                if (index < columns && at <= definition.Length - 20)
                {
                    var tc = definition.Slice(at, 20);
                    int flags = cellFormats[index] = U16(tc, 0);
                    cell = cell with
                    {
                        VerticalAlignment = ((flags >> 7) & 3) switch
                        {
                            1 => TextTableVerticalAlignment.Center, 2 => TextTableVerticalAlignment.Bottom, _ => TextTableVerticalAlignment.Top
                        },
                        Borders = ReadTableBorders(tc[4..], 4)
                    };
                    if ((flags & 0x601c) != 0)
                        Loss("DOC-TABLE-CELL", "表格", "部分单元格的文字方向或换行控制随 DOC 原件保留。");
                }
                var shading = Find(properties, 0xd612).Data.Span;
                if (shading.Length >= (index + 1) * 10)
                {
                    var fill = shading.Slice(index * 10, 10);
                    if (fill[7] != 0xff) cell = cell with { Fill = Color(fill[4..]) };
                    if (U16(fill, 8) != 0) Loss("DOC-TABLE-SHADING", "表格", "图案底纹按其背景色显示。");
                }
                table.Cells[index] = cell;
            }
            var borders = Find(properties, 0xd613).Data.Span;
            var rowBorders = borders.Length >= 48 ? ReadTableBorders(borders, 8) : null;
            var oldBorders = Find(properties, 0xd605).Data.Span;
            if (rowBorders is null && oldBorders.Length >= 24) rowBorders = ReadTableBorders(oldBorders, 4);
            var split = Find(properties, 0x3466);
            if (split.Code == 0) split = Find(properties, 0x3403);
            table.Rows.Add(new(Id("row", _rowIndex++), [.. table.Cells], positions, cellFormats,
                Flag(properties, 0x3404), split.Code != 0 ? split.Byte != 0 : null, rowBorders));
            table.Cells.Clear();
        }

        private static TextTableBorders? ReadTableBorders(ReadOnlySpan<byte> bytes, int stride)
        {
            var borders = new TextTableBorders();
            int count = Math.Min(6, bytes.Length / stride);
            for (int i = 0; i < count; i++)
            {
                var data = bytes.Slice(i * stride, stride);
                int style = stride == 4 ? data[1] : data[5];
                int size = stride == 4 ? data[0] : data[4];
                string? color = stride == 4 ?
                    data[2] > 0 && data[2] < IndexedColors.Length ? IndexedColors[data[2]] : null :
                    data[3] != 0xff ? Color(data) : null;
                var border = style switch
                {
                    0xff => TextTableBorder.Nil, 0 => TextTableBorder.None,
                    _ => new TextTableBorder(Enum.IsDefined((TextTableBorderStyle)style) ? (TextTableBorderStyle)style : TextTableBorderStyle.Single,
                        Math.Clamp(size, 2, 96), color)
                };
                borders = borders.With(TextTableBorders.EdgeOrder[i], border);
            }
            return borders.IsEmpty ? null : borders;
        }

        private void FinishTables(int depth)
        {
            while (_openTables.Count > depth)
            {
                var table = _openTables[^1];
                _openTables.RemoveAt(_openTables.Count - 1);
                if (table.Cell is not null || table.Cells.Count != 0 || table.Rows.Count == 0) CompleteRow(table, []);
                _tables.Add(BuildTable(table));
            }
        }

        private TextTable BuildTable(PendingTable table)
        {
            var edges = table.Rows.SelectMany(row => row.Positions).Distinct().Order().ToArray();
            bool uniform = edges.Length > MaximumColumns + 1;
            if (uniform)
                Loss("DOC-TABLE-GEOMETRY", "表格", "变化过多的列边界按同一网格对齐。");
            var widths = uniform ? Enumerable.Repeat(edges[^1] / 20d / table.Rows.Max(row => row.Cells.Length),
                table.Rows.Max(row => row.Cells.Length)).ToImmutableArray() :
                edges.Zip(edges.Skip(1), (left, right) => Math.Max(1, (right - left) / 20d)).ToImmutableArray();
            var rows = ImmutableArray.CreateBuilder<TextTableRow>(table.Rows.Count);
            var merges = ImmutableArray.CreateBuilder<CellRange>();
            var active = new Dictionary<(int Left, int Right), (int First, int Last)>();
            for (int rowIndex = 0; rowIndex < table.Rows.Count; rowIndex++)
            {
                _token.ThrowIfCancellationRequested();
                var row = table.Rows[rowIndex];
                var cells = ImmutableArray.CreateBuilder<TextTableCell>();
                var continued = new Dictionary<(int Left, int Right), (int First, int Last)>();
                int start = 0;
                for (int index = 0; index < row.Cells.Length;)
                {
                    int current = index++;
                    int flags = row.Flags[current];
                    var cell = row.Cells[current];
                    if ((flags & 3) >= 2)
                        while (index < row.Cells.Length && (row.Flags[index] & 3) == 1 && !HasMaterial(row.Cells[index])) index++;
                    int end = index == row.Cells.Length ? widths.Length :
                        uniform ? index : Array.BinarySearch(edges, row.Positions[index]);
                    var key = (start, end - 1);
                    cell = cell with { ColumnSpan = end - start };
                    int vertical = (flags >> 5) & 3;
                    if (vertical == 3) continued.Add(key, (rowIndex, rowIndex));
                    else if (vertical == 1 && !HasMaterial(cell) && active.Remove(key, out var previous))
                    {
                        var first = cell.Paragraphs[0];
                        cell = cell with { Paragraphs = [new TextParagraph(first.Id, [new TextRun("")])] };
                        continued.Add(key, (previous.First, rowIndex));
                    }
                    else if (vertical == 1)
                        Loss("DOC-TABLE-MERGE", "表格", "无法对应到上方单元格的纵向合并保留其内容。");
                    cells.Add(cell);
                    start = end;
                }
                SealMerges(active);
                active = continued;
                rows.Add(new(row.Id, cells.ToImmutable(), row.Header) { KeepTogether = row.KeepTogether, Borders = row.Borders });
            }
            SealMerges(active);
            return new(table.Id, table.After, widths, rows.MoveToImmutable())
            { ParentCellId = table.Owner, VerticalMerges = merges.ToImmutable() };

            void SealMerges(Dictionary<(int Left, int Right), (int First, int Last)> ranges)
            {
                foreach (var (column, row) in ranges)
                    if (row.Last > row.First) merges.Add(new(new(row.First, column.Left), new(row.Last, column.Right)));
            }
        }

        private bool HasMaterial(TextTableCell cell) => _nestedOwners.Contains(cell.Id) || cell.Paragraphs.Any(paragraph =>
            _bookmarkedParagraphs.Contains(paragraph.Id) || paragraph.Numbering is not null || !paragraph.Links.IsEmpty ||
            !paragraph.Fields.IsEmpty || paragraph.Runs.Any(run => run.Text.Length != 0 || run.Picture is not null));

        private sealed record PendingCell(Guid Id)
        {
            internal List<TextParagraph> Paragraphs { get; } = [];
        }

        private sealed record LegacyRow(Guid Id, ImmutableArray<TextTableCell> Cells, int[] Positions, ushort[] Flags,
            bool Header, bool? KeepTogether, TextTableBorders? Borders);

        private sealed record PendingTable(Guid Id, Guid? After, Guid? Owner)
        {
            internal List<LegacyRow> Rows { get; } = [];
            internal List<TextTableCell> Cells { get; } = [];
            internal PendingCell? Cell { get; set; }
        }
    }
}
