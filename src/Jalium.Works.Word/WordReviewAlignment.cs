using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal sealed class WordReviewAlignment
{
    internal readonly record struct Match(int Before, int After);

    internal static Match[] Paragraphs(ImmutableArray<TextParagraph> before, ImmutableArray<TextParagraph> after, CancellationToken token) =>
        Align(before, after, item => item.Id, item => item.NativeParagraphId?.ToString("X8", CultureInfo.InvariantCulture),
            item => item.Text, (left, right) => Related(left.Text, right.Text), token);

    internal static Match[] Tables(ImmutableArray<TextTable> before, ImmutableArray<TextTable> after, CancellationToken token) =>
        Align(before, after, item => item.Id, null, TableText, (left, right) => Related(TableText(left), TableText(right)), token);

    internal static Match[] Rows(ImmutableArray<TextTableRow> before, ImmutableArray<TextTableRow> after, CancellationToken token) =>
        Align(before, after, item => item.Id, item => item.Cells[0].Paragraphs[0].NativeParagraphId?.ToString("X8", CultureInfo.InvariantCulture),
            RowText, (left, right) => Related(RowText(left), RowText(right)), token);

    internal static Match[] Cells(ImmutableArray<TextTableCell> before, ImmutableArray<TextTableCell> after, CancellationToken token) =>
        Align(before, after, item => item.Id, null, CellText, (left, right) => Related(CellText(left), CellText(right)), token);

    private static Match[] Align<T>(ImmutableArray<T> before, ImmutableArray<T> after, Func<T, Guid> id,
        Func<T, string?>? native, Func<T, string> content, Func<T, T, bool> related, CancellationToken token)
    {
        var matches = new List<Match>(Math.Min(before.Length, after.Length));
        var left = new bool[before.Length];
        var right = new bool[after.Length];
        var identities = after.Select((item, index) => (Id: id(item), index)).ToDictionary(item => item.Id, item => item.index);
        for (int index = 0; index < before.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (identities.TryGetValue(id(before[index]), out int target)) Add(index, target);
        }
        if (native is not null) Unique(native);
        Unique(content);

        // Reordered items retain their correspondence. Only the monotone matches bound the remaining gaps.
        int startLeft = 0, startRight = 0;
        foreach (var step in Monotone(matches).Append(new Match(before.Length, after.Length)))
        {
            token.ThrowIfCancellationRequested();
            var oldGap = Unmatched(left, startLeft, step.Before);
            var newGap = Unmatched(right, startRight, step.After);
            int first = 0, lastOld = oldGap.Count - 1, lastNew = newGap.Count - 1;
            while (first <= lastOld && first <= lastNew && related(before[oldGap[first]], after[newGap[first]]))
            {
                Add(oldGap[first], newGap[first]);
                first++;
            }
            while (first <= lastOld && first <= lastNew && related(before[oldGap[lastOld]], after[newGap[lastNew]]))
                Add(oldGap[lastOld--], newGap[lastNew--]);
            if (lastOld == lastNew)
                for (int index = first; index <= lastOld; index++) Add(oldGap[index], newGap[index]);
            startLeft = step.Before + 1;
            startRight = step.After + 1;
        }
        return [.. matches.OrderBy(pair => pair.Before)];

        void Add(int first, int second)
        {
            left[first] = true;
            right[second] = true;
            matches.Add(new(first, second));
        }

        void Unique(Func<T, string?> key)
        {
            var originals = Collect(before, left, key, token);
            var revisions = Collect(after, right, key, token);
            foreach (var (value, first) in originals)
                if (first >= 0 && revisions.TryGetValue(value, out int second) && second >= 0) Add(first, second);
        }
    }

    private static Dictionary<string, int> Collect<T>(ImmutableArray<T> source, bool[] occupied, Func<T, string?> key, CancellationToken token)
    {
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < source.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (occupied[index] || key(source[index]) is not { Length: > 0 } value) continue;
            if (!keys.TryAdd(value, index)) keys[value] = -1;
        }
        return keys;
    }

    private static List<int> Unmatched(bool[] occupied, int from, int to)
    {
        var result = new List<int>();
        for (int index = from; index < to; index++)
            if (!occupied[index]) result.Add(index);
        return result;
    }

    private static IEnumerable<Match> Monotone(List<Match> matches)
    {
        var ordered = matches.OrderBy(pair => pair.Before).ToArray();
        var values = new int[ordered.Length];
        var positions = new int[ordered.Length];
        var prior = new int[ordered.Length];
        int used = 0;
        for (int index = 0; index < ordered.Length; index++)
        {
            int value = ordered[index].After;
            int position = Array.BinarySearch(values, 0, used, value);
            if (position < 0) position = ~position;
            values[position] = value;
            positions[position] = index;
            prior[index] = position > 0 ? positions[position - 1] : -1;
            if (position == used) used++;
        }
        var result = new Match[used];
        int current = used == 0 ? -1 : positions[used - 1];
        for (int index = used - 1; index >= 0; index--)
        {
            result[index] = ordered[current];
            current = prior[current];
        }
        return result;
    }

    private static bool Related(string first, string second) => first == second ||
        Math.Min(first.Length, second.Length) is int length && length >= 4 &&
        first.AsSpan().CommonPrefixLength(second) >= Math.Max(4, length / 2);

    private static string TableText(TextTable table) => string.Join('\u001c', table.Rows.Take(5).Select(RowText));
    private static string RowText(TextTableRow row) => string.Join('\u001d', row.Cells.Select(CellText)).Trim('\u001d');
    private static string CellText(TextTableCell cell) => string.Join('\u001e', cell.Paragraphs.Select(item => item.Text)).Trim('\u001e');
}
