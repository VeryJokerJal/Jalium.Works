using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal readonly record struct WorksheetRangeTranslation(Guid SourceId, string SourceName, CellRange Source,
    Guid DestinationId, string DestinationName, CellRange Destination, bool AcrossWorkbooks = false)
{
    internal bool SameSheet => !AcrossWorkbooks && SourceId == DestinationId;
    internal int RowOffset => Destination.Top - Source.Top;
    internal int ColumnOffset => Destination.Left - Source.Left;
    internal bool IsIdentity => SameSheet && RowOffset == 0 && ColumnOffset == 0;

    internal CellAddress AtDestination(CellAddress address) => new(address.Row + RowOffset, address.Column + ColumnOffset);
    internal CellAddress AtSource(CellAddress address) => new(address.Row - RowOffset, address.Column - ColumnOffset);
    internal CellRange AtDestination(CellRange range) => new(AtDestination(range.Start), AtDestination(range.End));

    internal static bool Contains(CellRange outer, CellRange inner) => outer.Contains(inner.Start) && outer.Contains(inner.End);

    internal bool TryAdjust(CellRange reference, out CellRange range, out bool movesSheet)
    {
        range = reference;
        movesSheet = false;
        if (!reference.Intersects(Source)) return false;
        if (Contains(Source, reference))
        {
            range = AtDestination(reference);
            movesSheet = !SameSheet;
            return true;
        }

        int top = Math.Max(reference.Top, Source.Top), bottom = Math.Min(reference.Bottom, Source.Bottom);
        int left = Math.Max(reference.Left, Source.Left), right = Math.Min(reference.Right, Source.Right);
        // A partially moved rectangle changes a reference only if the affected cells form an edge band.
        if (left == reference.Left && right == reference.Right && (!SameSheet || ColumnOffset == 0) &&
            TryEdge(reference.Top, reference.Bottom, top, bottom, RowOffset, out var rows))
        {
            range = new(new(reference.Start.Row <= reference.End.Row ? rows.First : rows.Last, reference.Start.Column),
                new(reference.Start.Row <= reference.End.Row ? rows.Last : rows.First, reference.End.Column));
            return range != reference;
        }
        if (top == reference.Top && bottom == reference.Bottom && (!SameSheet || RowOffset == 0) &&
            TryEdge(reference.Left, reference.Right, left, right, ColumnOffset, out var columns))
        {
            range = new(new(reference.Start.Row, reference.Start.Column <= reference.End.Column ? columns.First : columns.Last),
                new(reference.End.Row, reference.Start.Column <= reference.End.Column ? columns.Last : columns.First));
            return range != reference;
        }
        return false;
    }

    private bool TryEdge(int first, int last, int intersectFirst, int intersectLast, int offset, out (int First, int Last) remaining)
    {
        remaining = default;
        if (intersectFirst == first && intersectLast < last) remaining = (intersectLast + 1, last);
        else if (intersectFirst > first && intersectLast == last) remaining = (first, intersectFirst - 1);
        else return false;
        if (SameSheet)
            remaining = (Math.Min(remaining.First, intersectFirst + offset), Math.Max(remaining.Last, intersectLast + offset));
        return true;
    }
}

public static partial class WorkbookReferences
{
    internal static string RewriteMove(string formula, WorksheetRangeTranslation movement, string? originalSheet,
        string? currentSheet, IReadOnlySet<string>? localNames = null)
    {
        if (formula.Length == 0 || formula[0] != '=') return formula;
        var tokens = Scan(formula);
        bool qualifyNames = localNames is { Count: > 0 } && !tokens.Any(item =>
            item.Kind == ReferenceTokenKind.Word && (item.Text.Equals("LET", StringComparison.OrdinalIgnoreCase) || item.Text.Equals("LAMBDA", StringComparison.OrdinalIgnoreCase)));
        StringBuilder? output = null;
        int position = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            bool qualified = index >= 2 && tokens[index - 1].Text == "!";
            string? referencedSheet = qualified ? StructureSheet(tokens, index - 2) : originalSheet;
            bool ranged = index + 2 < tokens.Count && tokens[index + 1].Text == ":";
            if (!TryStructureAddress(tokens, index, ranged, out var first))
            {
                if (!qualified && qualifyNames && localNames!.Contains(token.Text) && token.Kind == ReferenceTokenKind.Word &&
                    (index + 1 == tokens.Count || tokens[index + 1].Text is not ("!" or "(")))
                    Replace(token.Start, token.End, SheetQualifier(originalSheet!) + token.Text);
                continue;
            }
            int startIndex = index;
            var last = first;
            int lastQualifier = -1;
            if (ranged)
            {
                int lastIndex = index + 2;
                if (lastIndex + 2 < tokens.Count && tokens[lastIndex + 1].Text == "!")
                {
                    lastQualifier = lastIndex;
                    lastIndex += 2;
                }
                if (!TryStructureAddress(tokens, lastIndex, true, out last) || first.Kind != last.Kind) continue;
                index = lastIndex;
                if (lastQualifier >= 0 && !SameSheet(referencedSheet, StructureSheet(tokens, lastQualifier, rangeEnd: true))) continue;
            }
            if (referencedSheet is null) continue;

            var reference = new CellRange(first.Cell, last.Cell);
            var adjusted = reference;
            string targetSheet = referencedSheet;
            if (first.Kind == StructureAddressKind.Cell && SameSheet(referencedSheet, movement.SourceName) &&
                movement.TryAdjust(reference, out adjusted, out bool movesSheet) && movesSheet)
                targetSheet = movement.DestinationName;
            bool renamed = !SameSheet(referencedSheet, targetSheet);
            bool addQualifier = !qualified && !SameSheet(targetSheet, currentSheet);
            if (!renamed && !addQualifier && adjusted == reference) continue;
            int start = qualified && renamed ? tokens[startIndex - 2].Start : token.Start;
            string prefix = (qualified && renamed || addQualifier) ? SheetQualifier(targetSheet) : "";
            string text = prefix + Format(first, adjusted.Start);
            if (ranged)
            {
                string separator = lastQualifier >= 0 && renamed
                    ? formula[first.Token.End..tokens[lastQualifier].Start] + SheetQualifier(targetSheet)
                    : formula[first.Token.End..last.Token.Start];
                text += separator + Format(last, adjusted.End);
            }
            Replace(start, tokens[index].End, text);
        }
        if (output is null) return formula;
        return output.Append(formula.AsSpan(position)).ToString();

        void Replace(int start, int end, string replacement)
        {
            output ??= new StringBuilder(formula.Length + 16);
            output.Append(formula.AsSpan(position, start - position)).Append(replacement);
            position = end;
        }

        static string Format(StructureAddress reference, CellAddress address)
        {
            if (reference.Cell == address) return reference.Token.Text;
            string original = reference.Token.Text;
            bool columnAbsolute = original.StartsWith('$');
            string column = (columnAbsolute ? "$" : "") + CellAddress.ColumnLabel(address.Column);
            string row = (original.IndexOf('$', columnAbsolute ? 1 : 0) >= 0 ? "$" : "") +
                (address.Row + 1).ToString(CultureInfo.InvariantCulture);
            return column + row;
        }

        static string SheetQualifier(string name)
        {
            bool simple = (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
                name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.');
            return simple ? name + "!" : "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'!";
        }
    }
}
