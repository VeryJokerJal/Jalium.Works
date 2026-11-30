using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

public static partial class WorkbookReferences
{
    internal static bool CanRemapNativeStructureFormula(string formula)
    {
        if (!formula.Contains('!')) return true;
        var tokens = Scan(formula);
        for (int index = 1; index < tokens.Count; index++)
        {
            if (tokens[index].Text != "!") continue;
            var qualifier = tokens[index - 1];
            // A three-dimensional range can include the edited sheet without naming it at either end.
            if (qualifier.Kind == ReferenceTokenKind.Sheet && qualifier.Text.Contains(':') ||
                index >= 3 && tokens[index - 2].Text == ":")
                return false;
        }
        return true;
    }

    internal static string RewriteStructure(string formula, string? formulaSheet, string editedSheet, WorksheetStructureChange change)
    {
        if (formula.Length == 0 || formula[0] != '=' ||
            !SameSheet(formulaSheet, editedSheet) && !formula.Contains('!'))
            return formula;
        var tokens = Scan(formula);
        StringBuilder? adjusted = null;
        int position = 0, brackets = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Text == "[") { brackets++; continue; }
            if (token.Text == "]" && brackets > 0) { brackets--; continue; }
            if (brackets > 0) continue;

            bool ranged = index + 2 < tokens.Count && tokens[index + 1].Text == ":";
            if (!TryStructureAddress(tokens, index, ranged, out var first)) continue;
            bool qualified = index >= 2 && tokens[index - 1].Text == "!";
            string? sheet = qualified ? StructureSheet(tokens, index - 2) : formulaSheet;

            int firstIndex = index;
            int lastIndex = ranged ? index + 2 : index;
            var last = first;
            if (ranged)
            {
                if (lastIndex + 2 < tokens.Count && tokens[lastIndex + 1].Text == "!")
                {
                    sheet = qualified && SameSheet(sheet, StructureSheet(tokens, lastIndex, rangeEnd: true)) ? sheet : null;
                    lastIndex += 2;
                }
                if (!TryStructureAddress(tokens, lastIndex, true, out last)) continue;
                index = lastIndex;
                if (first.Kind != last.Kind) continue;
            }
            if (!SameSheet(sheet, editedSheet) || !first.Uses(change.Axis)) continue;

            int start = first.Coordinate(change), end = last.Coordinate(change);
            var moved = ranged ? change.MoveReferenceRange(start, end)
                : change.MoveCoordinate(start) is { } value ? (value, value) : ((int, int)?)null;
            if (moved == (start, end)) continue;
            adjusted ??= new StringBuilder(formula.Length);
            int startIndex = moved is null && qualified ? firstIndex - 2 : firstIndex;
            adjusted.Append(formula.AsSpan(position, tokens[startIndex].Start - position));
            if (moved is { } interval)
            {
                adjusted.Append(first.Format(change, interval.Item1));
                if (ranged)
                {
                    adjusted.Append(formula.AsSpan(first.Token.End, last.Token.Start - first.Token.End));
                    adjusted.Append(last.Format(change, interval.Item2));
                }
            }
            else adjusted.Append("#REF!");
            position = tokens[lastIndex].End;
        }
        if (adjusted is null) return formula;
        adjusted.Append(formula.AsSpan(position));
        return adjusted.ToString();
    }

    private static bool SameSheet(string? left, string? right)
        => left is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string? StructureSheet(List<ReferenceToken> tokens, int index, bool rangeEnd = false)
    {
        var token = tokens[index];
        if (index > 0 && (tokens[index - 1].Kind == ReferenceTokenKind.Bracket || tokens[index - 1].Text == "]" ||
            !rangeEnd && tokens[index - 1].Text == ":")) return null;
        return token.Kind switch
        {
            ReferenceTokenKind.Sheet => token.Text[1..^1].Replace("''", "'", StringComparison.Ordinal),
            ReferenceTokenKind.Word or ReferenceTokenKind.Other => token.Text,
            _ => null
        };
    }

    private static bool TryStructureAddress(List<ReferenceToken> tokens, int index, bool wholeAxis, out StructureAddress address)
    {
        var token = tokens[index];
        address = default;
        if (IsAddress(tokens, index, out var cell))
        {
            address = new(token, StructureAddressKind.Cell, cell);
            return true;
        }
        if (!wholeAxis || token.Kind is not (ReferenceTokenKind.Word or ReferenceTokenKind.Other) ||
            index + 1 < tokens.Count && tokens[index + 1].Text == "!")
            return false;
        if (!TryRangeAxis(token.Text, out var axis, out int coordinate)) return false;
        address = axis == WorksheetAxis.Row
            ? new(token, StructureAddressKind.Row, new CellAddress(coordinate, 0))
            : new(token, StructureAddressKind.Column, new CellAddress(0, coordinate));
        return true;
    }

    internal static bool TryRangeAxis(string label, out WorksheetAxis axis, out int coordinate)
    {
        var text = label.AsSpan();
        if (!text.IsEmpty && text[0] == '$') text = text[1..];
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int row) && row is > 0 and <= CellAddress.RowCount)
        {
            axis = WorksheetAxis.Row;
            coordinate = row - 1;
            return true;
        }
        axis = WorksheetAxis.Column;
        coordinate = -1;
        if (text.Length is < 1 or > 3) return false;
        int column = 0;
        foreach (char character in text)
        {
            if (!char.IsAsciiLetter(character)) return false;
            column = column * 26 + char.ToUpperInvariant(character) - 'A' + 1;
        }
        coordinate = column - 1;
        return column <= CellAddress.ColumnCount;
    }

    private static bool TryWholeAxisRange(List<ReferenceToken> tokens, int index, out StructureAddress first, out StructureAddress last)
    {
        first = last = default;
        return index + 2 < tokens.Count && tokens[index + 1].Text == ":" &&
            TryStructureAddress(tokens, index, true, out first) && first.Kind != StructureAddressKind.Cell &&
            TryStructureAddress(tokens, index + 2, true, out last) && first.Kind == last.Kind;
    }

    private enum StructureAddressKind { Cell, Row, Column }

    private readonly record struct StructureAddress(ReferenceToken Token, StructureAddressKind Kind, CellAddress Cell)
    {
        internal bool Uses(WorksheetAxis axis) => Kind == StructureAddressKind.Cell ||
            (Kind == StructureAddressKind.Row ? WorksheetAxis.Row : WorksheetAxis.Column) == axis;

        internal int Coordinate(WorksheetStructureChange change) => change.Coordinate(Cell);

        internal string Format(WorksheetStructureChange change, int coordinate)
        {
            if (coordinate == Coordinate(change)) return Token.Text;
            var value = change.At(Cell, coordinate);
            bool leadingDollar = Token.Text.StartsWith('$');
            string leading = leadingDollar ? "$" : "";
            return Kind switch
            {
                StructureAddressKind.Row => leading + (value.Row + 1).ToString(CultureInfo.InvariantCulture),
                StructureAddressKind.Column => leading + CellAddress.ColumnLabel(value.Column),
                _ => leading + CellAddress.ColumnLabel(value.Column)
                    + (Token.Text.IndexOf('$', leadingDollar ? 1 : 0) >= 0 ? "$" : "")
                    + (value.Row + 1).ToString(CultureInfo.InvariantCulture)
            };
        }
    }
}
