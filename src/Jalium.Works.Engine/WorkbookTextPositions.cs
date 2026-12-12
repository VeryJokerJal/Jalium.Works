using System.Text;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    // Keep legacy Chinese byte positions deterministic on Windows, Linux and headless workers.
    private static class LegacyText
    {
        internal static readonly Encoding Encoding = CodePagesEncodingProvider.Instance.GetEncoding(936,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
    }

    /// <summary>Maps Excel character or byte positions to UTF-16 boundaries without slicing surrogate pairs.</summary>
    private readonly struct TextPositions
    {
        private readonly string _text;
        private readonly int[]? _offsets;
        internal int Length => _offsets is null ? _text.Length : _offsets.Length - 1;

        internal TextPositions(string text, bool bytes)
        {
            _text = text;
            if (bytes ? text.AsSpan().IndexOfAnyInRange('\u0080', '\uffff') < 0 :
                text.AsSpan().IndexOfAnyInRange('\ud800', '\udfff') < 0) return;
            int length = bytes ? LegacyText.Encoding.GetByteCount(text) : text.EnumerateRunes().Count();
            _offsets = new int[length + 1];
            int unit = 0;
            for (int offset = 0; offset < text.Length;)
            {
                int width = ScalarWidth(text, offset);
                _offsets[unit++] = offset;
                // Both halves of a double-byte character point to the same scalar.
                if (bytes && text[offset] >= 128 && LegacyText.Encoding.GetByteCount(text.AsSpan(offset, width)) == 2)
                    _offsets[unit++] = offset;
                offset += width;
            }
            _offsets[length] = text.Length;
        }

        private bool InsideBytePair(int position) =>
            _offsets is not null && position > 0 && _offsets[position - 1] == _offsets[position];

        internal int Offset(int position) => _offsets is null ? position : _offsets[InsideBytePair(position) ? position + 1 : position];

        internal int Position(int offset)
        {
            if (_offsets is null) return offset;
            int index = Array.BinarySearch(_offsets, offset);
            if (index < 0) return -1;
            return InsideBytePair(index) ? index - 1 : index;
        }

        internal string Slice(int start, int count)
        {
            if (count <= 0 || start >= Length) return "";
            int end = start + Math.Min(count, Length - start);
            if (_offsets is null) return _text[start..end];
            // Excel's byte functions fill a cut byte of a DBCS character with a single space.
            bool padLeft = InsideBytePair(start), padRight = InsideBytePair(end);
            int first = _offsets[padLeft ? start + 1 : start];
            int last = _offsets[end];
            return string.Concat(padLeft ? " " : "", _text.AsSpan(first, last - first), padRight ? " " : "");
        }
    }

    private static int ScalarWidth(string text, int offset) =>
        char.IsSurrogatePair(text, offset) ? 2 : 1;

    // SEARCH is a substring search. A star separates runs whose earliest non-overlapping matches
    // give the earliest valid start. A question mark consumes a complete Unicode scalar.
    private static int? FindWildcard(Evaluation context, string text, string pattern, int start)
    {
        if (pattern.IndexOfAny(['*', '?', '~']) < 0)
            return text.IndexOf(pattern, start, StringComparison.OrdinalIgnoreCase);

        var atoms = ParseWildcard(pattern);
        int result = atoms[0].Kind == WildcardKind.Multiple ? start : -1;
        for (int entry = 0; entry < atoms.Count;)
        {
            if (atoms[entry].Kind == WildcardKind.Multiple) { entry++; continue; }
            int end = entry + 1;
            while (end < atoms.Count && atoms[end].Kind != WildcardKind.Multiple) end++;
            bool found = false;
            while (start < text.Length)
            {
                int current = start, index = entry;
                while (index < end && current < text.Length)
                {
                    if (!context.Charge()) return null;
                    var atom = atoms[index];
                    if (atom.Kind == WildcardKind.Single) current += ScalarWidth(text, current);
                    else if (atom.Character == char.ToUpperInvariant(text[current])) current++;
                    else break;
                    index++;
                }
                if (index == end)
                {
                    if (result == -1) result = start;
                    start = current;
                    found = true;
                    break;
                }
                start += ScalarWidth(text, start);
            }
            if (!found) return -1;
            entry = end;
        }
        return result;
    }
}
