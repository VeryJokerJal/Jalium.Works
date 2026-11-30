using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal readonly record struct WorkbookAxisPatch(int Index, bool Size, bool Visibility);
internal sealed record WorkbookGridPatch(ImmutableArray<WorkbookAxisPatch> Rows, ImmutableArray<WorkbookAxisPatch> Columns,
    ImmutableArray<int> RebasedAnchors)
{
    internal bool IsEmpty => Rows.IsEmpty && Columns.IsEmpty;
    internal bool ChangesRowVisibility => Rows.Any(row => row.Visibility);
    internal bool ChangesVisibility => ChangesRowVisibility || Columns.Any(column => column.Visibility);

    internal static WorkbookGridPatch? Create(Worksheet before, Worksheet after)
    {
        var rows = Difference(before.RowHeights, after.RowHeights, before.ManuallyHiddenRows, after.ManuallyHiddenRows,
            before.AutomaticRowHeights, after.AutomaticRowHeights);
        var columns = Difference(before.ColumnWidths, after.ColumnWidths, before.ManuallyHiddenColumns, after.ManuallyHiddenColumns);
        var anchors = ImmutableArray.CreateBuilder<int>();
        WorksheetGridLayout? previousGrid = null, currentGrid = null;
        if (!ReadAnchors(before.Charts, after.Charts, chart => (chart.DrawingOrder, chart.Anchor), (first, second) =>
                first == second with { Anchor = first.Anchor }) ||
            !ReadAnchors(before.Drawings, after.Drawings, drawing => (drawing.DrawingOrder, drawing.Anchor), (first, second) =>
                first == second with { Anchor = first.Anchor }) ||
            !ReadAnchors(before.DrawingPassthrough, after.DrawingPassthrough, drawing => (drawing.DrawingOrder, drawing.Anchor), (first, second) =>
                first == second with { Anchor = first.Anchor }))
            return null;
        if (anchors.Count != 0 && rows.IsEmpty && columns.IsEmpty) return null;
        return new(rows, columns, anchors.ToImmutable());

        bool ReadAnchors<T>(ImmutableArray<T> original, ImmutableArray<T> revised, Func<T, (int Order, WorksheetChartAnchor? Anchor)> geometry,
            Func<T, T, bool> equalsExceptAnchor)
        {
            if (original == revised) return true;
            if (original.Length != revised.Length) return false;
            for (int index = 0; index < original.Length; index++)
            {
                if (!equalsExceptAnchor(original[index], revised[index])) return false;
                var (order, first) = geometry(original[index]);
                var (_, second) = geometry(revised[index]);
                if (first == second) continue;
                if (order < 0 || first is null || second is null || first != second with { From = first.From, To = first.To } ||
                    first.To.HasValue != second.To.HasValue)
                    return false;
                previousGrid ??= new WorksheetGridLayout(before);
                currentGrid ??= new WorksheetGridLayout(after);
                var expected = WorkbookCharts.ResizeAnchor(first, first, previousGrid, currentGrid);
                var predicted = currentGrid.ChartBounds(expected);
                var actual = currentGrid.ChartBounds(second);
                if (Math.Abs(predicted.X - actual.X) > .001 || Math.Abs(predicted.Y - actual.Y) > .001 ||
                    Math.Abs(predicted.Width - actual.Width) > .001 || Math.Abs(predicted.Height - actual.Height) > .001)
                    return false;
                anchors.Add(order);
            }
            return true;
        }
    }

    private static ImmutableArray<WorkbookAxisPatch> Difference(ImmutableDictionary<int, double> original,
        ImmutableDictionary<int, double> current, ImmutableArray<int> legacyHidden, ImmutableArray<int> hidden,
        ImmutableDictionary<int, double>? originalAutomatic = null, ImmutableDictionary<int, double>? currentAutomatic = null)
    {
        var sizes = ChangedSizes(original, current).Concat(ChangedSizes(originalAutomatic, currentAutomatic)).ToHashSet();
        var visibility = legacyHidden == hidden ? [] : legacyHidden.Where(index => hidden.BinarySearch(index) < 0)
            .Concat(hidden.Where(index => legacyHidden.BinarySearch(index) < 0)).ToHashSet();
        return [.. sizes.Union(visibility).Order().Select(index => new WorkbookAxisPatch(index, sizes.Contains(index), visibility.Contains(index)))];

        static IEnumerable<int> ChangedSizes(ImmutableDictionary<int, double>? before, ImmutableDictionary<int, double>? after)
        {
            if (ReferenceEquals(before, after)) yield break;
            if (before is not null)
                foreach (var (index, size) in before)
                    if (after is null || !after.TryGetValue(index, out double revised) || revised != size) yield return index;
            if (after is not null)
                foreach (int index in after.Keys)
                    if (before?.ContainsKey(index) != true) yield return index;
        }
    }
}
