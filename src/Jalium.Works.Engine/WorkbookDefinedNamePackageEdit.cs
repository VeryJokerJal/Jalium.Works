using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookDefinedNamePackageEdit(WorkbookDocument Baseline, WorkbookPackageLayout Layout,
    ImmutableArray<WorkbookDefinedName> Before, ImmutableArray<WorkbookDefinedName> After,
    ImmutableArray<WorkbookDefinedNameRewriter> Steps)
{
    internal static CompatibilityNotice Notice { get; } = new("XLS-PACKAGE-DEFINED-NAME-RENAME", "工作簿名称",
        CompatibilityImpact.Information, "保存将在原包更新名称与可识别的引用，并保留名称标识和关联部件。");

    internal static WorkbookDefinedNamePackageEdit? Create(WorkbookDocument before, WorkbookDocument after, WorkbookPackageLayout layout)
    {
        if (before.DefinedNames.Length != after.DefinedNames.Length || before.DefinedNames.SequenceEqual(after.DefinedNames))
            return null;
        var indices = before.DefinedNames.Select((name, index) => (name.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var pending = after.DefinedNames.Where(name => indices.TryGetValue(name.Id, out int index) &&
            before.DefinedNames[index].Name != name.Name).ToList();
        if (pending.Count == 0 || after.DefinedNames.Any(name => !indices.TryGetValue(name.Id, out int index) ||
            before.DefinedNames[index].WorksheetId != name.WorksheetId)) return null;

        var working = before;
        var steps = ImmutableArray.CreateBuilder<WorkbookDefinedNameRewriter>();
        var occupied = before.DefinedNames.ToDictionary(name => WorkbookNames.Key(name.WorksheetId, name.Name), name => name.Id);
        var destinations = after.DefinedNames.Select(name => WorkbookNames.Key(name.WorksheetId, name.Name)).ToHashSet();
        while (pending.Count != 0)
        {
            int index = pending.FindIndex(name => !occupied.TryGetValue(WorkbookNames.Key(name.WorksheetId, name.Name), out var id) || id == name.Id);
            if (index >= 0)
            {
                var name = pending[index];
                ApplyName(name.Id, name.Name);
                pending.RemoveAt(index);
                continue;
            }

            // A swap has no free final spelling. Use an intermediate name only in the rewrite plan.
            var first = pending[0];
            string temporary = "_WorksName_" + first.Id.ToString("N");
            while (occupied.ContainsKey(WorkbookNames.Key(first.WorksheetId, temporary)) ||
                destinations.Contains(WorkbookNames.Key(first.WorksheetId, temporary))) temporary += "_";
            ApplyName(first.Id, temporary);
        }

        var plan = new WorkbookDefinedNamePackageEdit(before, layout, before.DefinedNames, after.DefinedNames, steps.ToImmutable());
        var targets = after.Sheets.ToDictionary(sheet => sheet.Id);
        var sheets = RenameWorkbookName.RewriteSheets(before.Sheets, plan.Rewrite)
            .Select(sheet => targets.TryGetValue(sheet.Id, out var target) ? WorkbookWorksheetRename.MatchCollections(sheet, target) : sheet)
            .ToImmutableArray();
        var layouts = layout.Worksheets.ToBuilder();
        foreach (var (sheetId, source) in layout.Worksheets)
        {
            var groups = source.SharedFormulas.Groups;
            if (groups.IsEmpty) continue;
            var updated = groups.ToBuilder();
            foreach (var (index, group) in groups)
            {
                string formula = plan.Rewrite(group.NativeFormula, sheetId);
                if (formula != group.NativeFormula) updated[index] = group with { NativeFormula = formula };
            }
            layouts[sheetId] = source with { SharedFormulas = source.SharedFormulas with { Groups = updated.ToImmutable() } };
        }
        return plan with
        {
            Baseline = before with { DefinedNames = after.DefinedNames, Sheets = sheets },
            Layout = layout with { Worksheets = layouts.ToImmutable() }
        };

        void ApplyName(Guid id, string name)
        {
            int position = indices[id];
            var previous = working.DefinedNames[position];
            var replacement = previous with { Name = name };
            steps.Add(new(working, previous, replacement));
            occupied.Remove(WorkbookNames.Key(previous.WorksheetId, previous.Name));
            occupied.Add(WorkbookNames.Key(previous.WorksheetId, name), id);
            working = working with { DefinedNames = working.DefinedNames.SetItem(position, replacement) };
        }
    }

    internal string Rewrite(string formula, Guid? scope, bool workbookNamesOnly = false)
    {
        foreach (var step in Steps) formula = step.Rewrite(formula, scope, workbookNamesOnly);
        return formula;
    }
}
