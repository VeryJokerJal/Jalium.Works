using System.Globalization;
using static Jalium.Works.Engine.TextTableFormulaCode;

namespace Jalium.Works.Engine;

internal sealed partial class TextTableFormulaCalculation
{
    private static readonly FormulaValue ValueError = FormulaValue.Error("#VALUE!");
    private static readonly FormulaValue ReferenceError = FormulaValue.Error("#REF!");
    private static readonly FormulaValue NameError = FormulaValue.Error("#NAME?");
    private static readonly FormulaValue DivisionError = FormulaValue.Error("#DIV/0!");
    private static readonly FormulaValue LimitError = FormulaValue.Error("#NUM!");

    private FormulaValue Evaluate(FormulaField entry, Expression expression)
    {
        if (_evaluationDepth >= 256 || !Spend()) return LimitError;
        _evaluationDepth++;
        try
        {
            switch (expression)
            {
                case Number number: return FormulaValue.Numeric(number.Value);
                case Reference reference:
                    using (var values = References(entry, reference).GetEnumerator())
                    {
                        if (!values.MoveNext()) return FormulaValue.Numeric(0);
                        var value = values.Current;
                        if (value.Kind == FormulaValueKind.Error) return value;
                        return values.MoveNext() ? ValueError : FormulaValue.Numeric(value.Number);
                    }
                case Unary unary:
                    var operand = Evaluate(entry, unary.Operand);
                    return operand.Kind == FormulaValueKind.Error ? operand : FormulaValue.Numeric(unary.Operator switch
                    {
                        "-" => -operand.Number, "%" => operand.Number / 100, _ => operand.Number
                    });
                case Binary binary:
                    var left = Evaluate(entry, binary.Left);
                    if (left.Kind == FormulaValueKind.Error) return left;
                    var right = Evaluate(entry, binary.Right);
                    return right.Kind == FormulaValueKind.Error ? right : ApplyOperator(binary.Operator, left.Number, right.Number);
                case Call call:
                    return CallFunction(entry, call);
                default: return ValueError;
            }
        }
        finally { _evaluationDepth--; }
    }

    private static FormulaValue ApplyOperator(string op, double left, double right) => op switch
    {
        "+" => FormulaValue.Numeric(left + right),
        "-" => FormulaValue.Numeric(left - right),
        "*" => FormulaValue.Numeric(left * right),
        "/" => right == 0 ? DivisionError : FormulaValue.Numeric(left / right),
        "^" => FormulaValue.Numeric(Math.Pow(left, right)),
        "=" => Boolean(left == right),
        "<>" => Boolean(left != right),
        "<" => Boolean(left < right),
        "<=" => Boolean(left <= right),
        ">" => Boolean(left > right),
        ">=" => Boolean(left >= right),
        _ => ValueError
    };

    private FormulaValue CallFunction(FormulaField entry, Call call)
    {
        var arguments = call.Arguments;
        if (call.Name is "SUM" or "AVERAGE" or "COUNT" or "MIN" or "MAX" or "PRODUCT")
            return Aggregate(entry, call);
        if (call.Name == "DEFINED")
            return arguments.Length == 1 ? Boolean(Evaluate(entry, arguments[0]).Kind != FormulaValueKind.Error) : ValueError;

        int arity = call.Name switch
        {
            "TRUE" or "FALSE" => 0,
            "ABS" or "INT" or "NOT" or "SIGN" => 1,
            "AND" or "MOD" or "OR" or "ROUND" => 2,
            "IF" => 3,
            _ => -1
        };
        if (arguments.Length != arity) return ValueError;
        Span<double> values = stackalloc double[3];
        for (int index = 0; index < arity; index++)
        {
            var value = Evaluate(entry, arguments[index]);
            if (value.Kind == FormulaValueKind.Error) return value;
            values[index] = value.Number;
        }

        double first = values[0], second = values[1];
        return call.Name switch
        {
            "ABS" => FormulaValue.Numeric(Math.Abs(first)),
            "AND" => Boolean(first != 0 && second != 0),
            "FALSE" => Boolean(false),
            "IF" => FormulaValue.Numeric(first != 0 ? second : values[2]),
            "INT" => FormulaValue.Numeric(Math.Truncate(first)),
            "MOD" => second == 0 ? DivisionError : FormulaValue.Numeric(first % second),
            "NOT" => Boolean(first == 0),
            "OR" => Boolean(first != 0 || second != 0),
            "ROUND" => FormulaValue.Numeric(Round(first, second)),
            "SIGN" => FormulaValue.Numeric(Math.Sign(first)),
            "TRUE" => Boolean(true),
            _ => ValueError
        };
    }

    private FormulaValue Aggregate(FormulaField entry, Call call)
    {
        int count = 0;
        double total = 0;
        foreach (var argument in call.Arguments)
        {
            var values = argument is Reference reference ? References(entry, reference) : [Evaluate(entry, argument)];
            foreach (var value in values)
            {
                if (value.Kind == FormulaValueKind.Error) return value;
                if (value.Kind != FormulaValueKind.Number) continue;
                double number = value.Number;
                total = call.Name switch
                {
                    "COUNT" => 0,
                    "MIN" => count == 0 ? number : Math.Min(total, number),
                    "MAX" => count == 0 ? number : Math.Max(total, number),
                    "PRODUCT" => count == 0 ? number : total * number,
                    _ => total + number
                };
                count++;
            }
        }
        return call.Name switch
        {
            "COUNT" => FormulaValue.Numeric(count),
            "AVERAGE" => count == 0 ? DivisionError : FormulaValue.Numeric(total / count),
            _ => FormulaValue.Numeric(total)
        };
    }

    private static FormulaValue Boolean(bool value) => FormulaValue.Numeric(value ? 1 : 0);

    private static double Round(double value, double precision)
    {
        if (precision > 15) return value;
        if (precision <= -309) return 0;
        int digits = (int)precision;
        if (digits >= 0)
            return Math.Abs(value) < 1e28
                ? (double)Math.Round((decimal)value, digits, MidpointRounding.AwayFromZero)
                : value;
        double magnitude = Math.Pow(10, -digits);
        return Math.Round(value / magnitude, MidpointRounding.AwayFromZero) * magnitude;
    }

    private IEnumerable<FormulaValue> References(FormulaField entry, Reference reference)
    {
        if (!Spend()) { yield return LimitError; yield break; }
        var table = entry.Table;
        if (reference.Qualifier is { } qualifier)
        {
            if (!Bookmarks.TryGetValue(qualifier, out var target) || target.Table is null)
            {
                yield return ReferenceError;
                yield break;
            }
            table = target.Table;
        }
        else if (reference.Last is null && Direction(reference.First) is { } direction)
        {
            foreach (var value in Positions(entry, direction.Row, direction.Column)) yield return value;
            yield break;
        }

        if (!TryCoordinate(reference.First, entry.Slot.Range.Start, reference.Last is not null, out var first))
        {
            yield return reference.Last is null && reference.Qualifier is null && !IsFunction(reference.First) &&
                Bookmarks.TryGetValue(reference.First, out var bookmark)
                ? bookmark.Mark.End is null ? ReadSpan(bookmark.Paragraph, bookmark.Mark.Start, bookmark.Mark.Length) : ReferenceError
                : NameError;
            yield break;
        }
        var last = first;
        if (reference.Last is { } end && !TryCoordinate(end, entry.Slot.Range.Start, true, out last))
        {
            yield return ReferenceError;
            yield break;
        }

        int rows = table.Table.Rows.Length, columns = table.Table.ColumnWidths.Length;
        if (reference.Last is null && first.Row is { } row && first.Column is { } column)
        {
            yield return (uint)row < (uint)rows && (uint)column < (uint)columns
                ? ReadCell(table.Grid.Resolve(new(row, column))) : ReferenceError;
            yield break;
        }

        int top = Math.Min(first.Row ?? 0, last.Row ?? 0);
        int bottom = Math.Min(rows - 1, Math.Max(first.Row ?? rows - 1, last.Row ?? rows - 1));
        int left = Math.Min(first.Column ?? 0, last.Column ?? 0);
        int right = Math.Min(columns - 1, Math.Max(first.Column ?? columns - 1, last.Column ?? columns - 1));
        var seen = new HashSet<Guid> { entry.Slot.Cell.Id };
        if (left > right) yield break;
        for (int index = top; index <= bottom; index++)
        {
            foreach (var slot in table.Grid.Row(index))
            {
                if (slot.Range.Left > right) break;
                if (slot.Range.Right < left) continue;
                if (!Spend()) { yield return LimitError; yield break; }
                var owner = slot.IsOwner ? slot : table.Grid.Resolve(slot.Range.Start);
                if (seen.Add(owner.Cell.Id)) yield return ReadCell(owner);
            }
        }
    }

    private Dictionary<string, (TextParagraph Paragraph, ParagraphBookmark Mark, TableContext? Table)> Bookmarks =>
        _bookmarks ??= ReadBookmarks();

    private IEnumerable<FormulaValue> Positions(FormulaField entry, int rowStep, int columnStep)
    {
        var origin = entry.Slot.Range;
        int row = rowStep > 0 ? origin.Bottom + 1 : origin.Top + rowStep;
        int column = columnStep > 0 ? origin.Right + 1 : origin.Left + columnStep;
        var table = entry.Table;
        while ((uint)row < (uint)table.Table.Rows.Length && (uint)column < (uint)table.Table.ColumnWidths.Length)
        {
            if (!Spend()) { yield return LimitError; yield break; }
            var owner = table.Grid.Resolve(new(row, column));
            var value = ReadCell(owner);
            if (value.Kind == FormulaValueKind.Blank) yield break;
            yield return value;
            if (value.Kind == FormulaValueKind.Error) yield break;
            if (rowStep != 0) row = rowStep > 0 ? owner.Range.Bottom + 1 : owner.Range.Top - 1;
            if (columnStep != 0) column = columnStep > 0 ? owner.Range.Right + 1 : owner.Range.Left - 1;
        }
    }

    private static (int Row, int Column)? Direction(string name) => name switch
    {
        "ABOVE" => (-1, 0), "BELOW" => (1, 0), "LEFT" => (0, -1), "RIGHT" => (0, 1), _ => null
    };

    private static bool TryCoordinate(string name, CellAddress origin, bool range, out FormulaCoordinate coordinate)
    {
        coordinate = default;
        if (CellAddress.TryParse(name, out var a1))
        {
            coordinate = new(a1.Row, a1.Column);
            return true;
        }
        if (name is "R" or "C" && !range)
        {
            coordinate = name == "R" ? new(origin.Row, null) : new(null, origin.Column);
            return true;
        }
        var span = name.AsSpan();
        int split = span.IndexOf('C');
        if (span[0] == 'R' && split > 1 &&
            int.TryParse(span[1..split], NumberStyles.None, CultureInfo.InvariantCulture, out int row) && row > 0 &&
            int.TryParse(span[(split + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int column) && column > 0)
        {
            coordinate = new(row - 1, column - 1);
            return true;
        }
        if (!range) return false;
        if (span[0] == '$') span = span[1..];
        int index = 0;
        foreach (char letter in span)
        {
            if (letter is < 'A' or > 'Z') return false;
            index = index * 26 + letter - 'A' + 1;
            if (index > CellAddress.ColumnCount) return false;
        }
        if (index == 0) return false;
        coordinate = new(null, index - 1);
        return true;
    }

    private readonly record struct FormulaCoordinate(int? Row, int? Column);
}
