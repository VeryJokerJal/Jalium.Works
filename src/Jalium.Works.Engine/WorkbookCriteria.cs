using System.Globalization;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private FormulaValue ConditionalAggregate(Evaluation context)
        {
            bool countOnly = Name is "COUNTIF" or "COUNTIFS", multiple = Name.EndsWith('S');
            bool average = Name is "AVERAGEIF" or "AVERAGEIFS";
            int firstCriterion = multiple && !countOnly ? 1 : 0;
            int criteriaEnd = multiple ? Arguments.Count : 2;
            if (criteriaEnd - firstCriterion < 2 || (criteriaEnd - firstCriterion) % 2 != 0 ||
                (!multiple && (Arguments.Count < 2 || Arguments.Count > (countOnly ? 2 : 3))))
                return FormulaValue.Error("#VALUE!");

            var criteria = new List<(CellArea Area, Condition Condition)>();
            for (int position = firstCriterion; position < criteriaEnd; position += 2)
            {
                var argument = ResolveArea(Arguments[position], context);
                if (argument.Area is not { } area) return argument.Error;
                var operand = Arguments[position + 1].Evaluate(context);
                if (operand.Kind == FormulaValueKind.Error) return operand;
                criteria.Add((area, Condition.Parse(operand)));
            }

            var shape = criteria[0].Area;
            if (shape.Range.Count > RangeBudget)
                return FormulaValue.Error("#LIMIT!");
            if (criteria.Any(entry => entry.Area.Rows != shape.Rows || entry.Area.Columns != shape.Columns))
                return FormulaValue.Error("#VALUE!");

            var resultArea = shape;
            if (!countOnly && (multiple || IsPresent(2)))
            {
                var argument = ResolveArea(Arguments[multiple ? 0 : 2], context);
                if (argument.Area is not { } target) return argument.Error;
                if (!multiple)
                {
                    var extended = Subarea(target, 0, 0, shape.Rows, shape.Columns);
                    if (extended.Area is not { } adjusted) return extended.Error;
                    target = adjusted;
                }
                if (target.Rows != shape.Rows || target.Columns != shape.Columns)
                    return FormulaValue.Error("#VALUE!");
                resultArea = target;
            }

            double sum = 0;
            int count = 0;
            foreach (var (area, _) in criteria) context.TrackArea(area);
            if (!countOnly) context.TrackArea(resultArea);
            for (int row = 0; row < shape.Rows; row++)
            for (int column = 0; column < shape.Columns; column++)
            {
                bool matched = true;
                foreach (var (area, condition) in criteria)
                {
                    var candidate = area.At(context, row, column, track: false);
                    if (candidate.Kind == FormulaValueKind.Error && candidate.Text is "#LIMIT!" or "#CYCLE!")
                        return candidate;
                    bool? match = condition.Matches(context, candidate);
                    if (match is null) return FormulaValue.Error("#LIMIT!");
                    if (!match.Value) { matched = false; break; }
                }
                if (!matched) continue;
                if (countOnly) { count++; continue; }

                var selected = resultArea.At(context, row, column, track: false);
                if (selected.Kind == FormulaValueKind.Error) return selected;
                if (selected.Kind == FormulaValueKind.Number || (multiple && selected.Kind == FormulaValueKind.Boolean))
                {
                    sum += selected.Number;
                    count++;
                }
            }

            if (countOnly) return FormulaValue.Numeric(count);
            if (average) return count == 0 ? FormulaValue.Error("#DIV/0!") : FormulaValue.Numeric(sum / count);
            return FormulaValue.Numeric(sum);
        }
    }

    private sealed record Condition(string Operator, FormulaValue Operand, List<WildcardAtom>? Pattern)
    {
        internal static Condition Parse(FormulaValue value)
        {
            if (value.Kind == FormulaValueKind.Blank)
                return new("=", FormulaValue.Numeric(0), null);
            if (value.Kind != FormulaValueKind.Text)
                return new("=", value, null);

            string text = value.Text ?? "";
            string op = text.StartsWith("<=", StringComparison.Ordinal) || text.StartsWith(">=", StringComparison.Ordinal) || text.StartsWith("<>", StringComparison.Ordinal)
                ? text[..2] : text.Length != 0 && text[0] is '<' or '>' or '=' ? text[..1] : "";
            string argument = text[op.Length..];
            if (op.Length == 0) op = "=";
            if (double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
                return new(op, FormulaValue.Numeric(number), null);
            if (bool.TryParse(argument, out var flag))
                return new(op, FormulaValue.Boolean(flag), null);
            var pattern = op is "=" or "<>" && argument.IndexOfAny(['*', '?', '~']) != -1 ? ParseWildcard(argument) : null;
            return new(op, FormulaValue.String(argument), pattern);
        }

        internal bool? Matches(Evaluation context, FormulaValue candidate)
        {
            if (candidate.Kind == FormulaValueKind.Blank)
                return Operator == "=" && Operand.Kind == FormulaValueKind.Text && Operand.Text == "";
            if (candidate.Kind == FormulaValueKind.Error)
                return Operator == "=" && Operand.Kind == FormulaValueKind.Text && string.Equals(Operand.Text, candidate.Text, StringComparison.OrdinalIgnoreCase);
            if (Pattern is { } pattern)
            {
                bool? accepted = candidate.Kind == FormulaValueKind.Text ? MatchesWildcard(context, pattern, candidate.Text ?? "") : false;
                return accepted is null ? null : Operator == "<>" ? !accepted.Value : accepted.Value;
            }
            if (Operand.Kind == FormulaValueKind.Number && candidate.Kind == FormulaValueKind.Text && candidate.TryNumber(out var number))
                candidate = FormulaValue.Numeric(number);
            if (candidate.Kind != Operand.Kind)
                return Operator == "<>";
            int compared = CompareLookup(candidate, Operand);
            return Operator switch
            {
                "=" => compared == 0, "<>" => compared != 0, "<" => compared < 0, ">" => compared > 0,
                "<=" => compared <= 0, ">=" => compared >= 0, _ => false
            };
        }
    }
}
