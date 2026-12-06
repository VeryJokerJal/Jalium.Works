using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    private readonly record struct PivotValuePosition(ImmutableArray<FormulaValue> Row, ImmutableArray<FormulaValue> Column, int Measure);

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

    private static Dictionary<PivotValuePosition, CellStyle?>? ReadReportValueStyles(Worksheet sheet,
        WorkbookPivotDefinition previous, WorkbookPivotDefinition current, ProjectionState state)
    {
        if (!previous.RowFields.SequenceEqual(current.RowFields) || !previous.ColumnFields.SequenceEqual(current.ColumnFields) ||
            !previous.Measures.SequenceEqual(current.Measures)) return null;
        var result = new Dictionary<PivotValuePosition, CellStyle?>(new PivotValuePositionComparer());
        foreach (var (address, point) in state.Coordinates)
            result[ValuePosition(state, point)] = sheet.Cells.GetValueOrDefault(address)?.Style;
        return result;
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
