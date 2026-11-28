using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordTableSortType { Text, Number, Date }

public sealed record WordTableSortKey(int Column, WordTableSortType Type = WordTableSortType.Text,
    SortDirection Direction = SortDirection.Ascending);

/// <summary>Optional row bounds and key columns are zero-based. The end row is inclusive.</summary>
public sealed record WordTableSortOptions(ImmutableArray<WordTableSortKey> Keys, int? HeaderRows = null,
    int? FirstRow = null, int? LastRow = null, string? CultureName = null, bool MatchCase = false);

public static partial class WordSdk
{
    /// <summary>Stably sorts table records in one edit while keeping child tables and annotations with their cells.</summary>
    public static EditResult SortTable(WorksSession session, Guid tableId, WordTableSortOptions options, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableSorting.Sort(table, options));
}

internal static class WordTableSorting
{
    internal const int MaximumKeys = 3;

    internal static TextTable Sort(TextTable table, WordTableSortOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var keys = options.Keys;
        if (keys.IsDefaultOrEmpty || keys.Length > MaximumKeys ||
            keys.Any(key => key is null || (uint)key.Column >= (uint)table.ColumnWidths.Length ||
                !Enum.IsDefined(key.Type) || !Enum.IsDefined(key.Direction)))
            throw new ArgumentException("请指定 1 至 3 个有效的表格排序键。", nameof(options));
        int headers = options.HeaderRows ?? table.RepeatingHeaderRowCount;
        int first = options.FirstRow ?? 0, last = options.LastRow ?? table.Rows.Length - 1;
        if (headers < 0 || headers > table.Rows.Length || first < 0 || last < first || last >= table.Rows.Length)
            throw new ArgumentOutOfRangeException(nameof(options), "排序行与表头范围必须位于当前表格内。");
        var culture = options.CultureName is { } name ? CultureInfo.GetCultureInfo(name) : CultureInfo.CurrentCulture;
        first = Math.Max(first, headers);
        if (first > last) return table;

        var blocks = RowBlocks(table.VerticalMerges, first, last);
        if (blocks.Length < 2) return table;
        var grid = new TextTableGrid(table);
        var ordered = blocks.Select(block => new SortRecord(block, [.. keys.Select(key => SortValue.Read(
            WordTableStructure.CellText(grid.Resolve(new(block.Start, key.Column)).Cell), key.Type, culture))])).ToArray();
        var comparison = options.MatchCase ? CompareOptions.None : CompareOptions.IgnoreCase;
        Array.Sort(ordered, Compare);
        if (ordered.Select(record => record.Rows).SequenceEqual(blocks)) return table;

        var rows = table.Rows.ToBuilder();
        var destinations = new int[last - first + 1];
        int position = first;
        foreach (var record in ordered)
            for (int row = record.Rows.Start; row <= record.Rows.End; row++)
            {
                var model = table.Rows[row];
                // Repetition belongs to the table's leading positions even if those rows are explicitly sorted.
                bool header = table.Rows[position].Header;
                rows[position] = model.Header == header ? model : model with { Header = header };
                destinations[row - first] = position++;
            }
        var merges = table.VerticalMerges.Select(merge => merge.Top >= first && merge.Bottom <= last
            ? new CellRange(new(destinations[merge.Top - first], merge.Left), new(destinations[merge.Bottom - first], merge.Right))
            : merge).ToImmutableArray();
        return table with { Rows = rows.MoveToImmutable(), VerticalMerges = merges };

        int Compare(SortRecord left, SortRecord right)
        {
            for (int index = 0; index < keys.Length; index++)
            {
                var a = left.Values[index];
                var b = right.Values[index];
                int result = a.Missing.CompareTo(b.Missing);
                if (result != 0) return result;
                if (a.Missing) continue;
                var key = keys[index];
                if (key.Direction == SortDirection.Descending) (a, b) = (b, a);
                result = key.Type switch
                {
                    WordTableSortType.Number => a.Number.CompareTo(b.Number),
                    WordTableSortType.Date => a.Date.CompareTo(b.Date),
                    _ => culture.CompareInfo.Compare(a.Text, b.Text, comparison)
                };
                if (result != 0) return result;
            }
            return left.Rows.Start.CompareTo(right.Rows.Start);
        }
    }

    private static RowBlock[] RowBlocks(ImmutableArray<CellRange> merges, int first, int last)
    {
        int[] ends = Enumerable.Range(first, last - first + 1).ToArray();
        foreach (var merge in merges)
        {
            if (merge.Bottom < first || merge.Top > last) continue;
            if (merge.Top < first || merge.Bottom > last)
                throw new InvalidOperationException("排序边界穿过纵向合并格。请选择包含整个合并范围的行。");
            ends[merge.Top - first] = Math.Max(ends[merge.Top - first], merge.Bottom);
        }
        var blocks = new List<RowBlock>();
        for (int start = first; start <= last;)
        {
            int end = ends[start - first];
            for (int row = start + 1; row <= end; row++)
                end = Math.Max(end, ends[row - first]);
            blocks.Add(new(start, end));
            start = end + 1;
        }
        return blocks.ToArray();
    }

    private readonly record struct RowBlock(int Start, int End);
    private sealed record SortRecord(RowBlock Rows, SortValue[] Values);

    private readonly record struct SortValue(bool Missing, string? Text = null, double Number = 0, DateTime Date = default)
    {
        internal static SortValue Read(string value, WordTableSortType type, CultureInfo culture)
        {
            value = value.Trim();
            if (value.Length == 0) return new(true);
            return type switch
            {
                WordTableSortType.Number => TextTableNumbers.TryRead(value, culture, out double number) ? new(false, Number: number) : new(true),
                WordTableSortType.Date => DateTime.TryParse(value, culture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault,
                    out var date) ? new(false, Date: date) : new(true),
                _ => new(false, Text: value)
            };
        }
    }
}
