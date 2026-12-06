using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    private readonly record struct PivotValuePosition(ImmutableArray<FormulaValue> Row, ImmutableArray<FormulaValue> Column, int Measure);
    private sealed record PivotValueStyle(WorkbookPivotMeasure Measure, CellStyle? Style);

    private sealed class PivotValuePositionComparer : IEqualityComparer<PivotValuePosition>
    {
        public bool Equals(PivotValuePosition left, PivotValuePosition right) => left.Measure == right.Measure &&
            Members.Equals(left.Row, right.Row) && Members.Equals(left.Column, right.Column);

        public int GetHashCode(PivotValuePosition value) =>
            HashCode.Combine(Members.GetHashCode(value.Row), Members.GetHashCode(value.Column), value.Measure);
    }

    private static PivotValuePosition ValuePosition(ProjectionState state, Coordinate point) =>
        new(point.Row < 0 ? [] : state.RowLines[point.Row].Key,
            point.Column < 0 ? [] : state.ColumnGroups[point.Column].Key, point.Measure);

    private static Dictionary<PivotValuePosition, PivotValueStyle>? ReadReportValueStyles(Worksheet sheet,
        WorkbookPivotDefinition previous, WorkbookPivotDefinition current, ProjectionState state)
    {
        if (previous.Source != current.Source || !previous.RowFields.SequenceEqual(current.RowFields) ||
            !previous.ColumnFields.SequenceEqual(current.ColumnFields)) return null;
        var measurePositions = current.Measures.Select((measure, index) => (Key: Identity(measure), Index: index))
            .ToDictionary(item => item.Key, item => item.Index);
        var result = new Dictionary<PivotValuePosition, PivotValueStyle>(new PivotValuePositionComparer());
        foreach (var (address, point) in state.Coordinates)
        {
            var measure = previous.Measures[point.Measure];
            if (measurePositions.TryGetValue(Identity(measure), out int index))
                result[ValuePosition(state, point) with { Measure = index }] = new(measure, sheet.Cells.GetValueOrDefault(address)?.Style);
        }
        return result;

        static (int Field, WorkbookPivotAggregate Aggregate, string? Caption) Identity(WorkbookPivotMeasure measure) =>
            (measure.Field, measure.Aggregate, measure.Caption);
    }

    private static bool SameValueNumberFormat(WorkbookPivotMeasure left, WorkbookPivotMeasure right) =>
        left.IsPercentage == right.IsPercentage && left.NumberFormatCode == right.NumberFormatCode &&
        left.BuiltInNumberFormatId == right.BuiltInNumberFormatId;

    private static CellStyle? ApplyValueNumberFormat(CellStyle? style, WorkbookPivotMeasure? measure)
    {
        var before = style ?? new CellStyle();
        var formatted = WorksheetNamedStyles.Overlay(before, measure?.ValueNumberStyle() ?? new CellStyle(), WorksheetStyleParts.Number);
        if (formatted == before) return style;
        if (formatted.NamedStyle is { } named)
            formatted = formatted with { NamedStyle = named with { Inherited = named.Inherited & ~WorksheetStyleParts.Number } };
        return formatted == new CellStyle() ? null : formatted;
    }

    private static int CompactLabelIndent(ProjectionState state, CellAddress address)
    {
        if (address.Column != state.Projection.Range.Left) return 0;
        int index = address.Row - state.Projection.Range.Top - state.FilterRows - state.HeaderRows;
        return (uint)index < (uint)state.RowLines.Length ? Math.Max(0, state.RowLines[index].Key.Length - 1) : 0;
    }

    private static CellStyle? ClearReportIndent(CellStyle? style, ProjectionState? oldCompact, CellAddress address)
    {
        if (style is not { Indent: > 0 } || oldCompact is null || style.Indent != CompactLabelIndent(oldCompact, address)) return style;
        var cleared = style with { Indent = 0 };
        return cleared == new CellStyle() ? null : cleared;
    }

    private static CellStyle? ApplyReportIndent(CellStyle? style, ProjectionState state, CellAddress address)
    {
        int indent = CompactLabelIndent(state, address);
        if (indent == 0) return style;
        return (style ?? new CellStyle()) with
        {
            Indent = indent,
            HorizontalAlignment = style is null or { HorizontalAlignment: CellHorizontalAlignment.General }
                ? CellHorizontalAlignment.Left : style.HorizontalAlignment
        };
    }
}
