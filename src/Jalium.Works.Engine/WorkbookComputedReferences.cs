using System.Globalization;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed record ComputedRange(Expression First, Expression Last) : Expression
    {
        internal override bool MayReturnArray => true;
        internal AreaResult Resolve(Evaluation context)
        {
            var first = Function.ResolveArea(First, context);
            if (first.Area is not { } from) return first;
            var last = Function.ResolveArea(Last, context);
            if (last.Area is not { } to) return last;

            var source = context.Resolve(from);
            var target = context.Resolve(to);
            if (source.Area is not { } start || target.Area is not { } finish ||
                !StringComparer.OrdinalIgnoreCase.Equals(start.Sheet, finish.Sheet))
                return AreaResult.Failure("#REF!");

            var topLeft = new CellAddress(Math.Min(start.Range.Top, finish.Range.Top), Math.Min(start.Range.Left, finish.Range.Left));
            var bottomRight = new CellAddress(Math.Max(start.Range.Bottom, finish.Range.Bottom), Math.Max(start.Range.Right, finish.Range.Right));
            return AreaResult.Reference(new(new(topLeft, bottomRight), start.Sheet));
        }

        protected override FormulaValue EvaluateCore(Evaluation context)
        {
            var result = Resolve(context);
            return result.Area is { } area ? context.ScalarReference(area) : result.Error;
        }
    }

    private static bool TryR1C1Area(string text, CellAddress origin, out CellArea area)
    {
        area = default;
        ReadOnlySpan<char> input = text.AsSpan().Trim();
        int bang = input.LastIndexOf('!');
        string? sheet = null;
        if (bang >= 0)
        {
            var qualifier = input[..bang];
            if (qualifier.IsEmpty) return false;
            if (qualifier[0] == '\'')
            {
                if (qualifier.Length <= 2 || qualifier[^1] != '\'') return false;
                sheet = qualifier[1..^1].ToString().Replace("''", "'", StringComparison.Ordinal);
            }
            else sheet = qualifier.ToString();
            input = input[(bang + 1)..];
        }

        int colon = input.IndexOf(':');
        if (!TryR1C1Endpoint(colon < 0 ? input : input[..colon], origin, out int row, out int column) ||
            row < 0 && column < 0) return false;
        int lastRow = row, lastColumn = column;
        if (colon >= 0 && (!TryR1C1Endpoint(input[(colon + 1)..], origin, out lastRow, out lastColumn) ||
            (row < 0) != (lastRow < 0) || (column < 0) != (lastColumn < 0)))
            return false;
        var first = new CellAddress(row < 0 ? 0 : row, column < 0 ? 0 : column);
        var last = new CellAddress(lastRow < 0 ? CellAddress.RowCount - 1 : lastRow,
            lastColumn < 0 ? CellAddress.ColumnCount - 1 : lastColumn);
        area = new(new(first, last), sheet);
        return true;
    }

    private static bool TryR1C1Endpoint(ReadOnlySpan<char> text, CellAddress origin, out int row, out int column)
    {
        row = column = -1;
        if (!text.IsEmpty && text[0] is 'R' or 'r')
        {
            text = text[1..];
            if (!TryR1C1Coordinate(ref text, origin.Row, CellAddress.RowCount, out row)) return false;
        }
        if (!text.IsEmpty && text[0] is 'C' or 'c')
        {
            text = text[1..];
            if (!TryR1C1Coordinate(ref text, origin.Column, CellAddress.ColumnCount, out column)) return false;
        }
        return text.IsEmpty && (row >= 0 || column >= 0);
    }

    private static bool TryR1C1Coordinate(ref ReadOnlySpan<char> text, int origin, int count, out int coordinate)
    {
        coordinate = origin;
        long resolved = origin;
        if (!text.IsEmpty && text[0] == '[')
        {
            int end = text.IndexOf(']');
            if (end < 2 || !int.TryParse(text[1..end], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int offset))
                return false;
            resolved = (long)origin + offset;
            text = text[(end + 1)..];
        }
        else
        {
            int length = 0;
            while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
            if (length > 0)
            {
                if (!int.TryParse(text[..length], NumberStyles.None, CultureInfo.InvariantCulture, out int index)) return false;
                resolved = (long)index - 1;
                text = text[length..];
            }
        }
        if (resolved < 0 || resolved >= count) return false;
        coordinate = (int)resolved;
        return true;
    }
}
