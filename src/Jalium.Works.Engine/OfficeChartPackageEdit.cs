using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record OfficeChartPackageSource(string Part, EmbeddedOfficeChartSource? Embedded = null)
{
    internal OfficeChartPackageEdit? Plan(Guid id, SlideChart before, SlideChart after)
    {
        if (Embedded is null)
            return SlideChartWorkbookLink.CanReplaceCache(before, after) ?
                new(this, id, after, ImmutableDictionary<OfficeChartCell, FormulaValue>.Empty) : null;
        if (before.WorkbookLink is not null || after.WorkbookLink is not null) return null;
        if (Embedded.Rebuildable) return new(this, id, after, ImmutableDictionary<OfficeChartCell, FormulaValue>.Empty);
        if (before.Categories.Length != after.Categories.Length || before.Series.Length != after.Series.Length ||
            Embedded.Series.Length != before.Series.Length ||
            !(after with { Categories = before.Categories, Series = before.Series }).HasSameData(before))
            return null;

        var numericLabels = Embedded.Series.Where(series => series.Categories.Numeric).Select(series => series.Categories).Distinct().ToArray();
        if (numericLabels.Length != 0 && !before.Categories.SequenceEqual(after.Categories)) return null;
        var cells = new Dictionary<OfficeChartCell, (FormulaValue Before, FormulaValue After)>();
        for (int index = 0; index < before.Series.Length; index++)
        {
            var original = before.Series[index];
            var updated = after.Series[index];
            var binding = Embedded.Series[index];
            if (!string.Equals(original.Color, updated.Color, StringComparison.OrdinalIgnoreCase) ||
                !PlanRange(binding.Name, [FormulaValue.String(original.Name)], [FormulaValue.String(updated.Name)]) ||
                (!binding.Categories.Numeric &&
                    !PlanRange(binding.Categories, before.Categories.Select(FormulaValue.String), after.Categories.Select(FormulaValue.String))) ||
                !PlanRange(binding.Values, original.Values.Select(Number), updated.Values.Select(Number)))
                return null;
        }
        var changes = cells.Where(pair => pair.Value.Before != pair.Value.After)
            .ToImmutableDictionary(pair => pair.Key, pair => pair.Value.After);
        if (changes.Keys.Any(cell => numericLabels.Any(range => range.SheetId == cell.SheetId && range.Range.Contains(cell.Address))))
            return null;
        return new(this, id, after, changes);

        bool PlanRange(OfficeChartCellRange range, IEnumerable<FormulaValue> original, IEnumerable<FormulaValue> updated)
        {
            foreach (var (index, pair) in original.Zip(updated).Index())
            {
                var cell = new OfficeChartCell(range.SheetId, range.AddressAt(index));
                if (!cells.TryAdd(cell, pair) && cells[cell] != pair) return false;
            }
            return true;
        }

        static FormulaValue Number(double? value) => value is { } number ? FormulaValue.Numeric(number) : FormulaValue.Blank;
    }
}

internal sealed record EmbeddedOfficeChartSource(string Part, string Relationship, bool Rebuildable,
    ImmutableArray<OfficeChartSeriesCells> Series);

internal readonly record struct OfficeChartSeriesCells(OfficeChartCellRange Name, OfficeChartCellRange Categories,
    OfficeChartCellRange Values);

internal readonly record struct OfficeChartCellRange(Guid SheetId, CellRange Range, string Formula, bool Numeric = false)
{
    internal CellAddress AddressAt(int index) => Range.Top == Range.Bottom ? new(Range.Top, Range.Left + index)
        : new(Range.Top + index, Range.Left);
}

internal readonly record struct OfficeChartCell(Guid SheetId, CellAddress Address);

internal sealed record OfficeChartPackageEdit(OfficeChartPackageSource Source, Guid ChartId, SlideChart Chart,
    ImmutableDictionary<OfficeChartCell, FormulaValue> Cells);
