using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    private readonly record struct PivotValuePlan(WorkbookPivotValueDisplay Display, int RowBaseDepth, int ColumnBaseDepth)
    {
        public static PivotValuePlan Create(WorkbookPivotDefinition definition, WorkbookPivotMeasure measure) =>
            new(measure.ValueDisplay,
                measure.BaseField is { } row ? definition.RowFields.IndexOf(row) + 1 : 0,
                measure.BaseField is { } column ? definition.ColumnFields.IndexOf(column) + 1 : 0);

        internal PivotAxisRollups ForRows(GroupAxis axis, ImmutableArray<int> subtotals, bool showGrand) =>
            new(axis, subtotals, showGrand || Display is WorkbookPivotValueDisplay.PercentOfGrandTotal or WorkbookPivotValueDisplay.PercentOfColumnTotal,
                Display == WorkbookPivotValueDisplay.PercentOfParentRowTotal, RowBaseDepth);

        internal PivotAxisRollups ForColumns(GroupAxis axis, bool showGrand) =>
            new(axis, [], showGrand || Display is WorkbookPivotValueDisplay.PercentOfGrandTotal or WorkbookPivotValueDisplay.PercentOfRowTotal,
                Display == WorkbookPivotValueDisplay.PercentOfParentColumnTotal, ColumnBaseDepth);

        internal FormulaValue ValueAt(PivotCalculatedFields.MeasurePlan evaluator, Dictionary<Coordinate, MeasureSummary> summaries,
            Coordinate cell, GroupAxis rows, ImmutableArray<FormulaValue> rowPath, GroupAxis columns, ImmutableArray<FormulaValue> columnPath)
        {
            bool hasNumerator = summaries.TryGetValue(cell, out var source) || evaluator.IsCalculated;
            var numerator = hasNumerator ? evaluator.Result(source) : FormulaValue.Blank;
            if (Display == WorkbookPivotValueDisplay.Normal) return numerator;
            if (Display == WorkbookPivotValueDisplay.PercentOfParentTotal &&
                (rowPath.Length < RowBaseDepth || columnPath.Length < ColumnBaseDepth)) return FormulaValue.Blank;

            var total = Display switch
            {
                WorkbookPivotValueDisplay.PercentOfGrandTotal => cell with { Row = rows.GrandSummary, Column = columns.GrandSummary },
                WorkbookPivotValueDisplay.PercentOfRowTotal => cell with { Column = columns.GrandSummary },
                WorkbookPivotValueDisplay.PercentOfColumnTotal => cell with { Row = rows.GrandSummary },
                WorkbookPivotValueDisplay.PercentOfParentRowTotal =>
                    cell with { Row = rows.SummaryAt(rowPath, Math.Max(rowPath.Length - 1, 0), cell.Row) },
                WorkbookPivotValueDisplay.PercentOfParentColumnTotal =>
                    cell with { Column = columns.SummaryAt(columnPath, Math.Max(columnPath.Length - 1, 0), cell.Column) },
                WorkbookPivotValueDisplay.PercentOfParentTotal when RowBaseDepth > 0 =>
                    cell with { Row = rows.SummaryAt(rowPath, RowBaseDepth, cell.Row) },
                _ => cell with { Column = columns.SummaryAt(columnPath, ColumnBaseDepth, cell.Column) }
            };
            bool hasDenominator = summaries.TryGetValue(total, out var reference) || evaluator.IsCalculated;
            if (!hasNumerator && !hasDenominator) return FormulaValue.Blank;
            var denominator = hasDenominator ? evaluator.Result(reference) : FormulaValue.Blank;
            bool parent = Display is WorkbookPivotValueDisplay.PercentOfParentRowTotal or WorkbookPivotValueDisplay.PercentOfParentColumnTotal
                or WorkbookPivotValueDisplay.PercentOfParentTotal;
            if (parent && (denominator.Kind != FormulaValueKind.Number || denominator.Number == 0)) return FormulaValue.Blank;
            if (denominator.Kind == FormulaValueKind.Error) return denominator;
            if (numerator.Kind == FormulaValueKind.Error) return numerator;
            if (denominator.Number == 0) return FormulaValue.Error("#DIV/0!");
            double ratio = numerator.Number / denominator.Number;
            return double.IsFinite(ratio) ? FormulaValue.Numeric(ratio) : FormulaValue.Error("#NUM!");
        }
    }

    // Only aggregate paths that can supply a visible value or its divisor. Share prefix IDs across measures.
    private sealed class PivotAxisRollups(GroupAxis axis, ImmutableArray<int> subtotals, bool grand, bool immediateParent, int baseDepth)
    {
        private readonly Dictionary<int, int[]> _groups = [];

        internal ReadOnlySpan<int> ForGroup(int group)
        {
            if (_groups.TryGetValue(group, out var existing)) return existing;

            var path = axis.Groups[group].Key;
            Span<bool> depths = stackalloc bool[path.Length + 1];
            depths.Clear();
            depths[path.Length] = true;
            if (grand) depths[0] = true;
            if (immediateParent && path.Length > 0) depths[path.Length - 1] = true;
            if (baseDepth > 0 && baseDepth < path.Length) depths[baseDepth] = true;
            foreach (int depth in subtotals)
            {
                if (depth >= path.Length) break;
                depths[depth] = true;
                if (immediateParent) depths[depth - 1] = true;
            }

            var result = new List<int>();
            for (int depth = 0; depth < depths.Length; depth++)
                if (depths[depth]) result.Add(axis.SummaryAt(path, depth, group));
            var slots = result.ToArray();
            _groups.Add(group, slots);
            return slots;
        }
    }

    private static bool ValidPivotValueDisplay(WorkbookPivotDefinition definition, WorkbookPivotMeasure measure) =>
        Enum.IsDefined(measure.ValueDisplay) &&
        (measure.ValueDisplay == WorkbookPivotValueDisplay.PercentOfParentTotal
            ? measure.BaseField is { } field && (definition.RowFields.Contains(field) || definition.ColumnFields.Contains(field))
            : measure.BaseField is null) &&
        (measure.BuiltInNumberFormatId is { } format
            ? format is > 0 and < 164 && measure.NumberFormatCode is null
            : measure.NumberFormatCode is null || WorksheetNumberFormatting.IsStoredCode(measure.NumberFormatCode));
}
