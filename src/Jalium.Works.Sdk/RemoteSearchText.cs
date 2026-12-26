using System.Globalization;
using System.Text;

namespace Jalium.Works.Sdk;

/// <summary>Keep indexed fields, search ranges and excerpts on the same UTF-16 text element boundaries.</summary>
internal static class RemoteSearchText
{
    internal static int PrefixLength(string source, int limit)
    {
        if (limit <= 0) return 0;
        if (limit >= source.Length) return source.Length;
        // Include the next scalar when deciding whether the final cluster fits. Do not copy an unbounded field.
        var sample = source[..(limit + (char.IsSurrogatePair(source, limit) ? 2 : 1))];
        return Floor(StringInfo.ParseCombiningCharacters(sample), limit);
    }

    internal static int Find(string source, string query)
    {
        if (query.Length == 0) return -1;
        int start = source.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return -1;
        if (Simple(source)) return start;
        var breaks = StringInfo.ParseCombiningCharacters(source);
        while (start >= 0)
        {
            int end = start + query.Length;
            if (Array.BinarySearch(breaks, start) >= 0 && (end == source.Length || Array.BinarySearch(breaks, end) >= 0))
                return start;
            start = source.IndexOf(query, start + 1, StringComparison.OrdinalIgnoreCase);
        }
        return -1;
    }

    internal static bool ContainsRange(string source, int start, int length)
    {
        if (start < 0 || length <= 0 || start > source.Length - length) return false;
        if (Simple(source)) return true;
        var breaks = StringInfo.ParseCombiningCharacters(source);
        return Array.BinarySearch(breaks, start) >= 0 &&
            (start + length == source.Length || Array.BinarySearch(breaks, start + length) >= 0);
    }

    internal static bool IsDisplayControl(char value) => char.IsControl(value) ||
        value is '\u061C' or '\u200E' or '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';

    internal static (int Start, string Text, bool Continues) Excerpt(string source, int start, int length)
    {
        if (!ContainsRange(source, start, length) || length > 128) throw new ArgumentOutOfRangeException(nameof(start));
        const int budget = RemoteDocumentExcerpts.MaximumCharactersPerSource;
        int left = Math.Max(0, start - (budget - length) / 2);
        int right = (int)Math.Min(source.Length, (long)left + budget);
        left = Math.Max(0, right - budget);
        if ((left > 0 || right < source.Length) && !Simple(source))
        {
            var breaks = StringInfo.ParseCombiningCharacters(source);
            int index = Array.BinarySearch(breaks, left);
            if (index < 0) left = breaks[~index];
            if (right < source.Length) right = Floor(breaks, right);
        }
        // Replace control code units in place to preserve the mapping to the source.
        var text = source.AsSpan(left, right - left).ToArray();
        for (int i = 0; i < text.Length; i++)
            if (IsDisplayControl(text[i])) text[i] = ' ';
        return (left, new string(text), right < source.Length);
    }

    internal static string Snippet(string source, int start, int length)
    {
        int left = Math.Max(0, start - 48), right = Math.Min(source.Length, start + length + 48);
        if ((left > 0 || right < source.Length) && !Simple(source))
        {
            var breaks = StringInfo.ParseCombiningCharacters(source);
            int index = Array.BinarySearch(breaks, left);
            if (index < 0) left = breaks[~index];
            if (right < source.Length) right = Floor(breaks, right);
        }
        var display = new StringBuilder(right - left + 2);
        if (left > 0) display.Append('…');
        foreach (char value in source.AsSpan(left, right - left))
            if (value is not (>= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
                display.Append(char.IsControl(value) ? ' ' : value);
        if (right < source.Length) display.Append('…');
        return display.ToString();
    }

    private static bool Simple(string text) => text.AsSpan().IndexOfAnyExceptInRange('\0', '\u007F') < 0 &&
        !text.Contains("\r\n", StringComparison.Ordinal);

    private static int Floor(int[] breaks, int offset)
    {
        int index = Array.BinarySearch(breaks, offset);
        return index >= 0 ? offset : breaks[~index - 1];
    }
}
