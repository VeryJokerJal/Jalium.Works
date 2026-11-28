using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

/// <summary>One or more worksheet areas. Coverage and counts use the union, including for overlapping input areas.</summary>
public sealed class WorksheetSelection
{
    private readonly ImmutableArray<RowBand> _bands;
    private readonly ImmutableArray<ColumnSpan> _columns;

    private WorksheetSelection(ImmutableArray<CellRange> areas, ImmutableArray<RowBand> bands)
    {
        Areas = areas;
        _bands = bands;
        _columns = MergeColumns(areas);
        CellCount = bands.Sum(band => (long)(band.Bottom - band.Top + 1) * band.Columns.Sum(column => column.Last - column.First + 1));
    }

    public static WorksheetSelection Empty { get; } = new([], []);
    public ImmutableArray<CellRange> Areas { get; }
    public long CellCount { get; }
    public bool IsEmpty => _bands.IsEmpty;

    public static WorksheetSelection Create(IEnumerable<CellRange> areas)
    {
        ArgumentNullException.ThrowIfNull(areas);
        var supplied = areas.Take(DocumentValidation.MaximumCells + 1).ToImmutableArray();
        if (supplied.Length > DocumentValidation.MaximumCells)
            throw new InvalidOperationException("选区包含的区域数量超出工作簿容量。");
        var unique = supplied.Select(Normalize).Distinct().ToImmutableArray();
        if (unique.Length == 0) return Empty;
        if (unique.Length == 1) return Single(unique[0]);
        return new(unique, Sweep(unique, [], static (inside, _) => inside));
    }

    public static WorksheetSelection Single(CellRange range)
    {
        range = Normalize(range);
        return new([range], [new(range.Top, range.Bottom, [new(range.Left, range.Right)])]);
    }

    public bool Contains(CellAddress address)
    {
        int index = FirstBand(address.Row);
        return index < _bands.Length && _bands[index].Top <= address.Row &&
            HasColumn(_bands[index].Columns, address.Column);
    }

    public bool HasSelectedRow(int row)
    {
        int index = FirstBand(row);
        return index < _bands.Length && _bands[index].Top <= row;
    }

    public bool HasSelectedColumn(int column) => HasColumn(_columns, column);

    public bool Intersects(CellRange range)
    {
        for (int index = FirstBand(range.Top); index < _bands.Length && _bands[index].Top <= range.Bottom; index++)
        {
            var columns = _bands[index].Columns;
            int column = FirstColumn(columns, range.Left);
            if (column < columns.Length && columns[column].First <= range.Right) return true;
        }
        return false;
    }

    internal bool Covers(CellRange range)
    {
        int row = range.Top;
        for (int index = FirstBand(row); index < _bands.Length && _bands[index].Top <= row; index++)
        {
            var band = _bands[index];
            int column = FirstColumn(band.Columns, range.Left);
            if (column >= band.Columns.Length || band.Columns[column].First > range.Left || band.Columns[column].Last < range.Right)
                return false;
            if (band.Bottom >= range.Bottom) return true;
            row = band.Bottom + 1;
        }
        return false;
    }

    public WorksheetSelection Intersect(WorksheetSelection other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (IsEmpty || other.IsEmpty) return Empty;
        return FromBands(Sweep(Areas, other.Areas, static (inside, mask) => inside && mask));
    }

    public WorksheetSelection Except(WorksheetSelection other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (IsEmpty || other.IsEmpty) return this;
        return FromBands(Sweep(Areas, other.Areas, static (inside, mask) => inside && !mask));
    }

    /// <summary>Returns nonoverlapping rectangles covering the selection.</summary>
    public IEnumerable<CellRange> DisjointAreas()
    {
        foreach (var band in _bands)
            foreach (var column in band.Columns)
                yield return new(new(band.Top, column.First), new(band.Bottom, column.Last));
    }

    internal long VisibleCount(WorksheetAxisVisibility rows, WorksheetAxisVisibility columns) =>
        _bands.Sum(band => (long)(rows.CountBefore(band.Bottom + 1) - rows.CountBefore(band.Top)) *
            band.Columns.Sum(column => columns.CountBefore(column.Last + 1) - columns.CountBefore(column.First)));

    internal IEnumerable<CellAddress> Addresses()
    {
        foreach (var band in _bands)
        for (int row = band.Top; row <= band.Bottom; row++)
        foreach (var columns in band.Columns)
        for (int column = columns.First; column <= columns.Last; column++)
            yield return new(row, column);
    }

    internal static string AddressText(CellRange area)
    {
        if (area.Top == 0 && area.Bottom == CellAddress.RowCount - 1 && area.Count < (long)CellAddress.RowCount * CellAddress.ColumnCount)
            return CellAddress.ColumnLabel(area.Left) + ":" + CellAddress.ColumnLabel(area.Right);
        if (area.Left == 0 && area.Right == CellAddress.ColumnCount - 1 && area.Count < (long)CellAddress.RowCount * CellAddress.ColumnCount)
            return (area.Top + 1).ToString(CultureInfo.InvariantCulture) + ":" + (area.Bottom + 1).ToString(CultureInfo.InvariantCulture);
        return area.ToString();
    }

    private static CellRange Normalize(CellRange area)
    {
        if (!area.Start.IsValid || !area.End.IsValid)
            throw new ArgumentOutOfRangeException(nameof(area), "工作表地址超出范围。");
        return new(new(area.Top, area.Left), new(area.Bottom, area.Right));
    }

    private static WorksheetSelection FromBands(ImmutableArray<RowBand> bands)
    {
        if (bands.IsEmpty) return Empty;
        var areas = ImmutableArray.CreateBuilder<CellRange>();
        var latest = new Dictionary<ColumnSpan, int>();
        foreach (var band in bands)
        foreach (var column in band.Columns)
        {
            var end = new CellAddress(band.Bottom, column.Last);
            if (latest.TryGetValue(column, out int index) && areas[index].Bottom + 1 == band.Top)
                areas[index] = areas[index] with { End = end };
            else
            {
                latest[column] = areas.Count;
                areas.Add(new(new(band.Top, column.First), end));
            }
        }
        return new(areas.ToImmutable(), bands);
    }

    private static ImmutableArray<RowBand> Sweep(ImmutableArray<CellRange> areas, ImmutableArray<CellRange> mask,
        Func<bool, bool, bool> include)
    {
        var edges = new RowEdge[checked((areas.Length + mask.Length) * 2)];
        int count = 0;
        AddEdges(areas, secondary: false);
        AddEdges(mask, secondary: true);
        Array.Sort(edges, static (a, b) => a.Row.CompareTo(b.Row));
        var offsets = new SortedDictionary<int, (int Inside, int Mask)>();
        var bands = ImmutableArray.CreateBuilder<RowBand>();
        long projectedSpans = 0;
        int visited = 0;
        for (int index = 0; index < count;)
        {
            int row = edges[index].Row;
            do
            {
                var edge = edges[index++];
                Apply(edge.Left, edge.Delta, edge.Secondary);
                Apply(edge.Right + 1, -edge.Delta, edge.Secondary);
            } while (index < count && edges[index].Row == row);
            if (index == count || offsets.Count == 0) continue;

            visited += offsets.Count;
            if (visited > DocumentValidation.MaximumCells * 40)
                throw new InvalidOperationException("选区边界过于复杂。请缩小定位范围。");
            var spans = ImmutableArray.CreateBuilder<ColumnSpan>();
            int inside = 0, overlap = 0, start = 0;
            bool selected = false;
            foreach (var (column, totals) in offsets)
            {
                inside += totals.Inside;
                overlap += totals.Mask;
                bool next = include(inside > 0, overlap > 0);
                if (selected && !next) spans.Add(new(start, column - 1));
                else if (!selected && next) start = column;
                selected = next;
            }
            if (spans.Count == 0) continue;
            int bottom = edges[index].Row - 1;
            if (bands.Count > 0 && bands[^1].Bottom + 1 == row && bands[^1].Columns.SequenceEqual(spans))
                bands[^1] = bands[^1] with { Bottom = bottom };
            else
            {
                projectedSpans += spans.Count;
                if (projectedSpans > DocumentValidation.MaximumCells)
                    throw new InvalidOperationException("选区边界过于复杂。请缩小定位范围。");
                bands.Add(new(row, bottom, spans.ToImmutable()));
            }
        }
        return bands.ToImmutable();

        void AddEdges(ImmutableArray<CellRange> ranges, bool secondary)
        {
            foreach (var range in ranges)
            {
                edges[count++] = new(range.Top, range.Left, range.Right, 1, secondary);
                edges[count++] = new(range.Bottom + 1, range.Left, range.Right, -1, secondary);
            }
        }

        void Apply(int column, int delta, bool secondary)
        {
            var totals = offsets.GetValueOrDefault(column);
            if (secondary) totals.Mask += delta;
            else totals.Inside += delta;
            if (totals == (0, 0)) offsets.Remove(column);
            else offsets[column] = totals;
        }
    }

    private static ImmutableArray<ColumnSpan> MergeColumns(ImmutableArray<CellRange> areas)
    {
        if (areas.Length == 0) return [];
        if (areas.Length == 1) return [new(areas[0].Left, areas[0].Right)];
        var offsets = new int[CellAddress.ColumnCount + 1];
        foreach (var area in areas)
        {
            offsets[area.Left]++;
            offsets[area.Right + 1]--;
        }
        var result = ImmutableArray.CreateBuilder<ColumnSpan>();
        int total = 0, start = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            int next = total + offsets[i];
            if (total == 0 && next > 0) start = i;
            else if (total > 0 && next == 0) result.Add(new(start, i - 1));
            total = next;
        }
        return result.ToImmutable();
    }

    private int FirstBand(int row)
    {
        int low = 0, high = _bands.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_bands[middle].Bottom < row) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static int FirstColumn(ImmutableArray<ColumnSpan> columns, int column)
    {
        int low = 0, high = columns.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (columns[middle].Last < column) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static bool HasColumn(ImmutableArray<ColumnSpan> columns, int column)
    {
        int index = FirstColumn(columns, column);
        return index < columns.Length && columns[index].First <= column;
    }

    private readonly record struct RowEdge(int Row, int Left, int Right, int Delta, bool Secondary);
    private readonly record struct ColumnSpan(int First, int Last);
    private readonly record struct RowBand(int Top, int Bottom, ImmutableArray<ColumnSpan> Columns);
}
