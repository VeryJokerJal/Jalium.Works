using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    private readonly Dictionary<int, ReadOnlyMemory<byte>> _tables = [];
    private readonly Dictionary<int, (int Owner, ReadOnlyMemory<byte> Data)> _tableCells = [];
    private readonly Dictionary<int, string[]> _cellText = [];
    private int _tableWork;

    // TCD is indexed by the story's position in STRS, not its SYID. Offsets are UTF-16 positions before
    // normalising line breaks. Each internal boundary points to CR. The final token is the story length.
    private static string[]? SplitCells(string raw, ReadOnlySpan<byte> offsets)
    {
        if (offsets.Length < 16 || !raw.EndsWith('\r')) return null;
        int last = I32(offsets, 0);
        if (last is < 0 or >= 4096 || offsets.Length != 16 + 4 * last ||
            I32(offsets, 4) != 0 || I32(offsets, 12 + last * 4) != raw.Length) return null;
        var parts = new string[last + 1];
        int first = 0;
        for (int i = 0; i <= last; i++)
        {
            int end = i == last ? raw.Length - 1 : I32(offsets, 12 + 4 * i);
            if (end < first || end >= raw.Length || raw[end] != '\r') return null;
            parts[i] = raw[first..end].ReplaceLineEndings("\n");
            first = end + 1;
        }
        return parts;
    }

    private (SlideTable Table, int Story, bool Overflow)? MakeTable(int id, LogicalBounds outer,
        Func<SlideObject, bool> overflows)
    {
        if (!_tables.TryGetValue(id, out var body)) return null;
        try
        {
            var properties = Record(body);
            int rows = properties[0x66].Number, columns = properties[0x67].Number;
            if (rows is < 1 or > SlideTable.MaximumRows || columns is < 1 or > SlideTable.MaximumColumns ||
                rows * columns > 4096 || (_tableWork += rows * columns) > 32768) return null;
            int story = properties[0x27].Number;
            if (!_cellText.TryGetValue(story, out var labels) ||
                !_tableCells.TryGetValue(properties[0x6b].Number, out var cells) || cells.Owner != id ||
                _layout!.Objects.Values.Any(item => item.Story == story)) return null;
            var directory = Record(cells.Data);
            if (directory[1].Number != labels.Length || labels.Length > rows * columns) return null;

            var sizes = Fields(properties[0x6d].Data).Take(columns + rows + 1).ToArray();
            if (sizes.Length != columns + rows) return null;
            var widths = Dimensions(sizes[..columns], outer.Width);
            var heights = Dimensions(sizes[columns..], outer.Height);
            var result = new SlideTableCell[rows, columns];
            var borders = SlideTableBorders.Uniform("#74817F", .6);
            var margins = new SlideTableMargins(2, 1, 2, 1);
            var merged = ImmutableArray.CreateBuilder<SlideTableRange>();
            var occupied = new bool[rows, columns];
            int coverage = 0, index = 0;
            bool overflow = false;
            foreach (var source in Fields(directory[2].Data))
            {
                token.ThrowIfCancellationRequested();
                if (source is not { Id: 0, Type: 0x88 } || index >= labels.Length) return null;
                var values = Record(source.Data);
                int At(byte key) => values.TryGetValue(key, out var value) ? value.Number : 0;
                var range = new SlideTableRange(At(1), At(3), At(2), At(4));
                if (range.Top < 0 || range.Left < 0 || range.Bottom < range.Top || range.Right < range.Left ||
                    range.Bottom >= rows || range.Right >= columns) return null;
                for (int row = range.Top; row <= range.Bottom; row++)
                    for (int column = range.Left; column <= range.Right; column++)
                    {
                        if (occupied[row, column]) return null;
                        occupied[row, column] = true;
                        coverage++;
                    }
                if (range.Top != range.Bottom || range.Left != range.Right) merged.Add(range);
                var bounds = new LogicalBounds(0, 0, widths[range.Left..(range.Right + 1)].Sum(),
                    heights[range.Top..(range.Bottom + 1)].Sum());
                var cell = new SlideTableCell(labels[index++], Borders: borders, Margins: margins,
                    Anchor: SlideCellAnchor.Center, PointSize: 11);
                if (cell.Text.Length > 0)
                {
                    while (true)
                    {
                        var position = new PositionedSlideTableCell(range, cell, bounds);
                        if (position.TextBounds is { Width: > 0, Height: > 0 } && !overflows(position.RichTextObject())) break;
                        if (cell.PointSize <= 7) { overflow = true; break; }
                        cell = cell with { PointSize = cell.PointSize - 1 };
                    }
                }
                result[range.Top, range.Left] = cell;
            }
            if (index != labels.Length || coverage != rows * columns) return null;
            var table = new SlideTable([.. widths], [.. Enumerable.Range(0, rows).Select(r =>
                new SlideTableRow(heights[r], [.. Enumerable.Range(0, columns).Select(c => result[r, c] ?? new())]))])
                { Merges = merged.ToImmutable() };
            table.Validate();
            return (table, story, overflow);
        }
        catch (Exception error) when (InvalidPart(error) || error is KeyNotFoundException) { return null; }
    }

    private Dictionary<byte, Field> Record(ReadOnlyMemory<byte> data)
    {
        var result = new Dictionary<byte, Field>();
        foreach (var part in Fields(data))
            if (!result.TryAdd(part.Id, part)) throw Bad();
        return result;
    }

    private double[] Dimensions(Field[] sizes, double total)
    {
        var values = new double[sizes.Length];
        for (int index = 0; index < sizes.Length; index++)
        {
            if (sizes[index].Type != 0x88) throw Bad();
            int units = Record(sizes[index].Data)[2].Number;
            if (units <= 0) throw Bad();
            values[index] = units;
        }
        double factor = total / values.Sum();
        for (int i = 0; i < values.Length; i++)
        {
            values[i] *= factor;
            if (values[i] < 1) throw Bad();
        }
        return values;
    }
}
