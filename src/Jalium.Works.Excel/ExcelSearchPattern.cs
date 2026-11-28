using System.Text;
using System.Text.RegularExpressions;

namespace Jalium.Works.Excel;

internal readonly record struct ExcelTextMatches(int Count, int First, int Last, string? Replacement, bool TooLong);

internal sealed class ExcelSearchPattern
{
    private const int MaximumCellLength = 32_767;
    private readonly string _query;
    private readonly StringComparison _comparison;
    private readonly bool _wholeCell;
    private readonly Regex? _pattern;

    internal ExcelSearchPattern(ExcelSearchOptions options)
    {
        _query = options.Query;
        _wholeCell = options.MatchWholeCell;
        _comparison = options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!options.Wildcards || _query.Length == 0) return;
        const string scalar = @"(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[^\uD800-\uDFFF])";
        var expression = new StringBuilder();
        if (_wholeCell) expression.Append(@"\A");
        for (int index = 0; index < _query.Length; index++)
        {
            char term = _query[index];
            if (term == '~' && index + 1 < _query.Length && _query[index + 1] is '~' or '*' or '?')
                expression.Append(Regex.Escape(_query[++index].ToString()));
            else if (term == '*')
            {
                while (index + 1 < _query.Length && _query[index + 1] == '*') index++;
                expression.Append(scalar).Append('*');
            }
            else if (term == '?') expression.Append(scalar);
            else expression.Append(Regex.Escape(term.ToString()));
        }
        if (_wholeCell) expression.Append(@"\z");
        try
        {
            _pattern = new(expression.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking |
                (options.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromMilliseconds(150));
        }
        catch (NotSupportedException error) { throw new ArgumentException("通配符表达式过于复杂，请缩短查找文字。", nameof(options), error); }
    }

    internal ExcelTextMatches Scan(string text, string? replace, Action<int, int>? replacementSpan = null)
    {
        if (_query.Length == 0) return new(1, 0, text.Length, null, false);
        if (text.Length == 0) return default;
        int count = 0, first = 0, last = 0, cursor = 0;
        StringBuilder? rewritten = null;
        bool tooLong = false;
        if (_pattern is not null)
        {
            try
            {
                foreach (var match in _pattern.EnumerateMatches(text))
                    Accept(match.Index, match.Length);
            }
            catch (RegexMatchTimeoutException) { throw new InvalidOperationException("通配符匹配超时，请缩小范围或简化表达式。"); }
        }
        else if (_wholeCell)
        {
            if (text.Equals(_query, _comparison)) Accept(0, text.Length);
        }
        else
        {
            for (int offset = 0; (offset = text.IndexOf(_query, offset, _comparison)) >= 0; offset += _query.Length)
                Accept(offset, _query.Length);
        }
        if (count == 0) return default;
        if (rewritten is not null && rewritten.Length + text.Length - cursor > MaximumCellLength) tooLong = true;
        return new(count, first, last, tooLong || rewritten is null ? null : rewritten.Append(text.AsSpan(cursor)).ToString(), tooLong);

        void Accept(int offset, int matchLength)
        {
            if (matchLength == 0 || SplitsScalar(offset) || SplitsScalar(offset + matchLength)) return;
            if (count++ == 0) first = offset;
            last = offset + matchLength;
            if (replace is null || tooLong || text.AsSpan(offset, matchLength).SequenceEqual(replace)) return;
            if ((rewritten?.Length ?? 0) + offset - cursor + replace.Length > MaximumCellLength) { tooLong = true; return; }
            (rewritten ??= new StringBuilder(text.Length)).Append(text.AsSpan(cursor, offset - cursor)).Append(replace);
            cursor = last;
            replacementSpan?.Invoke(offset, last);
        }

        bool SplitsScalar(int offset) => offset > 0 && offset < text.Length && char.IsHighSurrogate(text[offset - 1]) && char.IsLowSurrogate(text[offset]);
    }
}
