using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal readonly record struct WorkbookNativeTableChange(Guid Sheet, string SheetName, string Part, WorkbookTable Before, WorkbookTable After)
{
    internal bool FiltersChanged => Before.ShowFilterButtons != After.ShowFilterButtons ||
        !WorksheetFilters.Equal(new(Before.FilterRange, Before.FilterColumns), new(Before.FilterRange, After.FilterColumns));

    internal bool UpdatesVisibility => (FiltersChanged || Before.FilterRange != After.FilterRange || !Before.Columns.SequenceEqual(After.Columns) ||
        Before.Style != After.Style) && (!Before.FilterColumns.IsEmpty || !After.FilterColumns.IsEmpty);
}

internal sealed record WorkbookTablePackageEdit(ImmutableArray<WorkbookNativeTableChange> Tables, WorkbookTableReferenceRewriter References)
{
    internal bool NeedsCalculation => !References.IsEmpty || Tables.Any(change => change.Before.Range != change.After.Range ||
        change.Before.HasTotalsRow != change.After.HasTotalsRow || change.UpdatesVisibility ||
        !change.Before.Columns.SequenceEqual(change.After.Columns));

    internal static bool TryCreate(WorkbookDocument previous, WorkbookDocument current, WorkbookPackageLayout source,
        out WorkbookTablePackageEdit? tables, out CompatibilityNotice? blocked)
    {
        tables = null;
        blocked = null;
        var changed = ImmutableArray.CreateBuilder<WorkbookNativeTableChange>();
        for (int index = 0; index < current.Sheets.Length; index++)
        {
            var sheet = current.Sheets[index];
            var prior = previous.Sheets[index];
            if (sheet.Tables.SequenceEqual(prior.Tables)) continue;
            if (sheet.Id != prior.Id || sheet.Tables.Length != prior.Tables.Length) return false;
            for (int position = 0; position < sheet.Tables.Length; position++)
            {
                var after = sheet.Tables[position];
                var before = prior.Tables[position];
                if (before == after) continue;
                if (before.Id != after.Id || before.Range.Start != after.Range.Start ||
                    before.Range.Right != after.Range.Right || before.Columns.Length != after.Columns.Length ||
                    !SameSort(WorksheetSorting.ForTable(before.SortState, after), after.SortState))
                    return false;
                if (!source.Worksheets.TryGetValue(sheet.Id, out var native) ||
                    !native.Structure.Tables.TryGetValue(after.Id, out string? part))
                {
                    blocked = Loss(sheet.Name, "表格的源部件含有无法安全更新的定义。");
                    return false;
                }

                var change = new WorkbookNativeTableChange(sheet.Id, sheet.Name, part, before, after);
                if (change.FiltersChanged && after.FilterColumns.Any(column => IsUnsupportedNewFilter(before, column)))
                {
                    blocked = Loss($"{sheet.Name}!{after.Range}", "此筛选条件需要额外的原生格式记录。");
                    return false;
                }
                if (change.UpdatesVisibility && (!native.OrderedCoordinates || native.DefaultRowsHidden ||
                    native.UnmodeledRowFilters || prior.AdvancedFilter is { IsActive: true }))
                {
                    blocked = Loss(sheet.Name, "表格共享工作表的其它隐藏行设置，需要一并保留。");
                    return false;
                }
                changed.Add(change);
            }
        }

        if (changed.Count == 0) return true;
        var references = new WorkbookTableReferenceRewriter(changed.Select(change =>
            new WorkbookTableReferenceChange(change.Sheet, change.SheetName, change.Before, change.After)));
        if (!references.IsEmpty && source.StructureReferenceBlock is { } hazard)
        {
            blocked = Loss(hazard.Location, "表名或标题变化涉及需要保留的原生公式或扩展。");
            return false;
        }
        tables = new(changed.ToImmutable(), references);
        return true;
    }

    internal Worksheet? ProjectDependencies(Worksheet previous, Worksheet current)
    {
        if (!References.RewriteConditions(previous).SequenceEqual(current.ConditionalFormats) ||
            !References.RewriteValidations(previous).SequenceEqual(current.Validations) ||
            previous.Charts.Length != current.Charts.Length)
            return null;
        var expected = WorkbookCharts.RewriteSources(previous, formula => References.Rewrite(formula)).Charts;
        var charts = expected.ToBuilder();
        for (int index = 0; index < expected.Length; index++)
        {
            var chart = current.Charts[index];
            if (chart with { Series = expected[index].Series, Anchor = expected[index].Anchor } != expected[index] ||
                !chart.Series.SequenceEqual(expected[index].Series)) return null;
            charts[index] = expected[index] with { Series = chart.Series };
        }
        return previous with { Tables = current.Tables, ConditionalFormats = current.ConditionalFormats,
            Validations = current.Validations, Charts = charts.ToImmutable() };
    }

    internal static bool SameFilterColumn(WorkbookTable before, WorksheetFilterColumn column)
    {
        var prior = before.FilterColumns.FirstOrDefault(item => item.Column == column.Column);
        return prior is not null && WorksheetFilters.Equal(new(before.FilterRange, [prior]), new(before.FilterRange, [column]));
    }

    private static bool IsUnsupportedNewFilter(WorkbookTable before, WorksheetFilterColumn column)
        => (column.Criteria is WorksheetColorFilter || column.Criteria is WorksheetIconFilter icon && WorksheetIconSets.IsExtended(icon.Set)) &&
            !SameFilterColumn(before, column);

    private static bool SameSort(WorksheetSortState? before, WorksheetSortState? after)
        => before == after || before is not null && after is not null && before.Range == after.Range &&
            before.Options == after.Options && before.Keys.SequenceEqual(after.Keys);

    private static CompatibilityNotice Loss(string location, string reason) =>
        new("XLS-PACKAGE-TABLE-SETTINGS", location, CompatibilityImpact.PotentialLoss,
            reason + " 修改后的表格可以另存兼容副本。");
}
