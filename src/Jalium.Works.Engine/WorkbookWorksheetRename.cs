using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookWorksheetRename(
    WorkbookDocument Baseline, WorkbookPackageLayout Layout, ImmutableDictionary<string, string> Names, Func<string, string> Rewrite)
{
    internal static CompatibilityNotice Notice { get; } = new("XLS-PACKAGE-WORKSHEET-RENAME", "工作表名称",
        CompatibilityImpact.Information, "保存将在原包更新工作表名称和相关引用，并保留工作表编号及关联部件。");

    internal static WorkbookWorksheetRename? Create(WorkbookDocument before, WorkbookDocument after,
        WorkbookPackageLayout layout, out CompatibilityNotice? blocked)
    {
        blocked = null;
        var beforeNames = before.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
        var names = after.Sheets.Where(sheet => beforeNames.TryGetValue(sheet.Id, out var previous) && previous != sheet.Name)
            .ToImmutableDictionary(sheet => beforeNames[sheet.Id], sheet => sheet.Name, StringComparer.OrdinalIgnoreCase);
        var structural = WorkbookCellEdits.StructuralBase(after) ?? after;
        var steps = WorkbookStructureEdits.Between(before, structural).OfType<WorkbookSheetRename>()
            .Where(step => beforeNames.ContainsKey(step.Sheet)).ToArray();
        if (names.IsEmpty && steps.Length == 0) return null;
        if (!layout.CanPreserveIdentity || !layout.CanAppendWorksheets)
        {
            blocked = new("XLS-PACKAGE-WORKSHEET-RENAME-DEPENDENCY", layout.WorkbookPart, CompatibilityImpact.PotentialLoss,
                "源工作簿的工作表编号或对象标识需要单独保留。可将改名另存为兼容副本。");
            return null;
        }

        foreach (var step in steps) beforeNames[step.Sheet] = step.To;
        bool canReplay = steps.Length > 0 && after.Sheets.All(sheet =>
            !beforeNames.TryGetValue(sheet.Id, out var name) || name == sheet.Name);
        string Rewrite(string formula)
        {
            if (!canReplay) return WorkbookReferences.RenameSheetQualifiers(formula, name => names.GetValueOrDefault(name));
            foreach (var step in steps) formula = WorkbookReferences.Rename(formula, step.From, step.To);
            return formula;
        }

        // The cell patcher compares ordinary edits against the source after the native name updates.
        var afterSheets = after.Sheets.ToDictionary(sheet => sheet.Id);
        var model = before with
        {
            Sheets = before.Sheets.Select(sheet =>
            {
                var revised = WorkbookReferences.RewriteWorksheetFormulas(sheet, Rewrite);
                if (names.TryGetValue(sheet.Name, out var name)) revised = revised with { Name = name };
                return afterSheets.TryGetValue(sheet.Id, out var target) ? MatchCollections(revised, target) : revised;
            }).ToImmutableArray(),
            DefinedNames = before.DefinedNames.Select(name =>
            {
                var formula = Rewrite(name.Formula);
                return formula == name.Formula ? name : name with { Formula = formula };
            }).ToImmutableArray()
        };
        var worksheets = layout.Worksheets.ToBuilder();
        foreach (var (id, sheet) in layout.Worksheets)
        {
            var groups = sheet.SharedFormulas.Groups;
            if (groups.IsEmpty) continue;
            var revised = groups.ToBuilder();
            foreach (var (index, group) in groups)
            {
                string formula = Rewrite(group.NativeFormula);
                if (formula != group.NativeFormula) revised[index] = group with { NativeFormula = formula };
            }
            worksheets[id] = sheet with { SharedFormulas = sheet.SharedFormulas with { Groups = revised.ToImmutable() } };
        }
        return new(model, layout with { Worksheets = worksheets.ToImmutable() }, names, Rewrite);
    }

    internal static Worksheet MatchCollections(Worksheet source, Worksheet target)
    {
        if (source.ConditionalFormats != target.ConditionalFormats &&
            source.ConditionalFormats.Length == target.ConditionalFormats.Length &&
            source.ConditionalFormats.Zip(target.ConditionalFormats).All(pair =>
                pair.First with { Condition = pair.Second.Condition } == pair.Second &&
                EqualConditions(pair.First.Condition, pair.Second.Condition)))
            source = source with { ConditionalFormats = target.ConditionalFormats };
        if (source.Validations != target.Validations && source.Validations.SequenceEqual(target.Validations))
            source = source with { Validations = target.Validations };
        if (source.Tables != target.Tables && source.Tables.Length == target.Tables.Length && source.Tables.Zip(target.Tables).All(pair =>
            pair.First with { Columns = pair.Second.Columns } == pair.Second && pair.First.Columns.SequenceEqual(pair.Second.Columns)))
            source = source with { Tables = target.Tables };
        if (source.Charts != target.Charts && source.Charts.Length == target.Charts.Length && source.Charts.Zip(target.Charts).All(pair =>
            pair.First with { Series = pair.Second.Series } == pair.Second && pair.First.Series.Length == pair.Second.Series.Length &&
            pair.First.Series.Zip(pair.Second.Series).All(items => SeriesEqual(items.First, items.Second))))
            source = source with { Charts = target.Charts };
        return source;

        static bool SeriesEqual(WorksheetChartSeries first, WorksheetChartSeries second) =>
            first with { Values = second.Values, Categories = second.Categories, NameSource = second.NameSource,
                BubbleSizes = second.BubbleSizes } == second &&
            EqualSource(first.Values, second.Values) && EqualSource(first.Categories, second.Categories) &&
            EqualSource(first.NameSource, second.NameSource) && EqualSource(first.BubbleSizes, second.BubbleSizes);

        static bool EqualSource(WorksheetChartSource? first, WorksheetChartSource? second) =>
            first == second || first is not null && second is not null && first with { Cache = second.Cache } == second &&
            first.Cache.SequenceEqual(second.Cache);

        static bool EqualConditions(WorksheetCondition expected, WorksheetCondition current) => (expected, current) switch
        {
            (ColorScaleCondition first, ColorScaleCondition second) => first.Stops.SequenceEqual(second.Stops),
            (IconSetCondition first, IconSetCondition second) => first with { Thresholds = second.Thresholds } == second &&
                first.Thresholds.SequenceEqual(second.Thresholds),
            _ => expected == current
        };
    }
}
