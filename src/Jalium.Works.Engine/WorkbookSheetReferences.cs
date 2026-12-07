using System.Text;

namespace Jalium.Works.Engine;

public static partial class WorkbookReferences
{
    internal static string RenameSheetQualifiers(string formula, Func<string, string?> resolve)
    {
        if (!formula.Contains('!')) return formula;
        var tokens = Scan(formula);
        StringBuilder? rewritten = null;
        int position = 0;
        for (int index = 1; index < tokens.Count; index++)
        {
            if (tokens[index].Text != "!" || !TrySheetName(index - 1, out int firstIndex, out var first)) continue;
            string? last = null;
            if (firstIndex >= 2 && tokens[firstIndex - 1].Text == ":" &&
                TrySheetName(firstIndex - 2, out int endpointStart, out var endpoint) &&
                (endpointStart == 0 || tokens[endpointStart - 1].Text != "!"))
            {
                (first, last) = (endpoint, first);
                firstIndex = endpointStart;
            }

            string bookPrefix = "";
            if (firstIndex > 0 && tokens[firstIndex - 1].Kind == ReferenceTokenKind.Bracket)
            {
                bookPrefix = tokens[--firstIndex].Text;
                if (!IsLocalBook(bookPrefix)) continue;
            }
            else if (first.StartsWith('[') && first.IndexOf(']') is int closing && closing >= 0)
            {
                bookPrefix = first[..(closing + 1)];
                if (!IsLocalBook(bookPrefix)) continue;
                first = first[(closing + 1)..];
            }

            // Quoted 3-D references can enclose both sheet names in one token.
            if (last is null && first.IndexOf(':') is int separator && separator >= 0)
            {
                last = first[(separator + 1)..];
                first = first[..separator];
            }
            if (first.Contains('[') || first.Contains(']') || last?.Contains('[') == true || last?.Contains(']') == true)
                continue;

            string? renamedFirst = resolve(first);
            string? renamedLast = last is null ? null : resolve(last);
            if (renamedFirst is null && renamedLast is null) continue;

            var firstToken = tokens[firstIndex];
            var lastToken = tokens[index - 1];
            rewritten ??= new StringBuilder(formula.Length);
            rewritten.Append(formula.AsSpan(position, firstToken.Start - position));
            rewritten.Append('\'').Append(bookPrefix).Append((renamedFirst ?? first).Replace("'", "''", StringComparison.Ordinal));
            if (last is not null)
                rewritten.Append(':').Append((renamedLast ?? last).Replace("'", "''", StringComparison.Ordinal));
            rewritten.Append('\'');
            position = lastToken.End;
        }

        return rewritten is null ? formula : rewritten.Append(formula.AsSpan(position)).ToString();

        bool TrySheetName(int end, out int start, out string name)
        {
            start = end;
            var token = tokens[end];
            if (token.Kind == ReferenceTokenKind.Sheet)
            {
                name = token.Text[1..^1].Replace("''", "'", StringComparison.Ordinal);
                return true;
            }
            if (!IsUnquotedName(token))
            {
                name = "";
                return false;
            }

            while (start > 0 && tokens[start - 1].End == tokens[start].Start && IsUnquotedName(tokens[start - 1]))
                start--;
            name = start == end ? token.Text : formula[tokens[start].Start..token.End];
            return true;
        }

        static bool IsUnquotedName(ReferenceToken token) =>
            token.Kind is ReferenceTokenKind.Word or ReferenceTokenKind.Other &&
            token.Text.AsSpan().IndexOfAny("!:,;^*/+-&=<>%(){}[]\\?'\"#@") < 0;

        static bool IsLocalBook(string prefix) =>
            prefix.Length > 2 && prefix.AsSpan(1, prefix.Length - 2).IndexOfAnyExcept('0') < 0;
    }
}
