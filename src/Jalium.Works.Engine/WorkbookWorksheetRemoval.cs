using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorksheetRemovalDependency(Guid Target, Guid? Owner, string Part);

internal sealed record WorkbookWorksheetRemoval(WorkbookDocument Baseline, WorkbookPackageLayout Layout,
    ImmutableHashSet<Guid> Removed, ImmutableArray<int> DestinationIndices, ImmutableArray<WorkbookDeletedReferences> References)
{
    internal static CompatibilityNotice Notice { get; } = new("XLS-PACKAGE-WORKSHEET-DELETE", "工作表删除",
        CompatibilityImpact.Information, "保存将在原包删除工作表及其专用部件，并更新公式、名称和工作簿视图。");

    internal static CompatibilityNotice Blocked(string part, string detail) =>
        new("XLS-PACKAGE-WORKSHEET-DELETE-DEPENDENCY", part, CompatibilityImpact.PotentialLoss, detail);

    internal static WorkbookWorksheetRemoval? Create(WorkbookDocument before, WorkbookDocument after, WorkbookPackageLayout layout,
        out CompatibilityNotice? blocked)
    {
        blocked = null;
        var current = after.Sheets.ToDictionary(sheet => sheet.Id);
        var removed = before.Sheets.Where(sheet => !current.ContainsKey(sheet.Id)).Select(sheet => sheet.Id).ToImmutableHashSet();
        if (removed.IsEmpty) return null;
        if (before.VbaProject is not null || !layout.CanPreserveIdentity || !layout.CanReorderWorksheets || !layout.CanChangeFormulas ||
            layout.CopySources.Count != before.Sheets.Length ||
            layout.CopySources.Values.Select(sheet => sheet.Root).Distinct(StringComparer.OrdinalIgnoreCase).Count() != before.Sheets.Length)
        {
            blocked = Blocked(layout.WorkbookPart, "源工作表关系、作用域、VBA 绑定或计算链需要单独保留。");
            return null;
        }
        if (layout.WorksheetRemovalDependencies.FirstOrDefault(item =>
                removed.Contains(item.Target) && (item.Owner is not { } owner || !removed.Contains(owner))) is { } dependency)
        {
            blocked = Blocked(dependency.Part, "其所属的保留部件仍在使用待删除的工作表。");
            return null;
        }

        var all = before.Sheets.Concat(after.Sheets.Where(sheet => !layout.CopySources.ContainsKey(sheet.Id)))
            .ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
        var pending = removed.ToHashSet();
        var steps = ImmutableArray.CreateBuilder<WorkbookDeletedReferences>();
        var projected = before;
        foreach (var deletion in WorkbookWorksheetChanges.Deletions(after))
        {
            if (!pending.Remove(deletion.SheetId)) continue;
            Apply(ImmutableHashSet.Create(deletion.SheetId), deletion.SheetOrder);
        }
        if (pending.Count != 0) Apply(pending, [.. projected.Sheets.Select(sheet => sheet.Id)]);

        projected = WorkbookCharts.PreserveLostSources(before, projected);
        var retained = projected.Sheets.Select(sheet => WorkbookWorksheetRename.MatchCollections(sheet, current[sheet.Id])).ToImmutableArray();
        projected = projected with { Sheets = retained };
        var destinations = retained.Select((sheet, index) => (sheet.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        var indices = before.Sheets.Select(sheet => destinations.GetValueOrDefault(sheet.Id, -1)).ToImmutableArray();
        var identities = layout.WorksheetIdentities.Where(pair => !RemovedIdentity(pair.Key, indices))
            .ToImmutableDictionary(pair => WorkbookWorksheetTabsEdit.ReindexKey(pair.Key, indices), pair => pair.Value, StringComparer.Ordinal);
        var references = steps.ToImmutable();
        var remaining = layout.Worksheets.RemoveRange(removed).ToBuilder();
        foreach (var (id, sheet) in remaining.ToArray())
        {
            if (sheet.SharedFormulas.Groups.IsEmpty) continue;
            var groups = sheet.SharedFormulas.Groups.ToBuilder();
            foreach (var (number, group) in sheet.SharedFormulas.Groups)
            {
                var formula = RewriteFormula(references, group.NativeFormula, id);
                if (formula != group.NativeFormula) groups[number] = group with { NativeFormula = formula };
            }
            remaining[id] = sheet with { SharedFormulas = sheet.SharedFormulas with { Groups = groups.ToImmutable() } };
        }
        var next = layout with
        {
            Worksheets = remaining.ToImmutable(),
            CopySources = layout.CopySources.RemoveRange(removed),
            FormulaCount = Math.Max(0, layout.FormulaCount - removed.Sum(id => layout.CopySources[id].Formulas)),
            WorksheetIdentities = identities,
            WorksheetRemovalDependencies = [.. layout.WorksheetRemovalDependencies.Where(item =>
                !removed.Contains(item.Target) && (item.Owner is not { } owner || !removed.Contains(owner)))]
        };
        return new(projected, next, removed, indices, references);

        void Apply(IReadOnlySet<Guid> targets, ImmutableArray<Guid> order)
        {
            var references = new WorkbookDeletedReferences(projected, targets, order.Where(all.ContainsKey).Select(id => all[id]));
            steps.Add(references);
            projected = references.Project(projected);
        }
    }

    internal WorkbookDocument Project(WorkbookDocument snapshot)
    {
        foreach (var step in References) snapshot = step.Project(snapshot);
        return snapshot;
    }

    internal string Rewrite(string formula, Guid? scope = null) => RewriteFormula(References, formula, scope);

    internal bool DeletesSheet(string name) => References.Any(reference => reference.DeletesSheet(name));

    internal static bool RemovedIdentity(string key, ImmutableArray<int> indices) =>
        WorkbookWorksheetTabsEdit.TryOrdinal(key, out _, out _, out int index) && index < indices.Length && indices[index] < 0;

    private static string RewriteFormula(ImmutableArray<WorkbookDeletedReferences> steps, string formula, Guid? scope)
    {
        foreach (var step in steps) formula = step.Rewrite(formula, scope);
        return formula;
    }
}

internal sealed class WorkbookDeletedReferences
{
    private readonly IReadOnlySet<Guid> _removed;
    private readonly string[] _sheetOrder;
    private readonly Dictionary<string, int> _positions;
    private readonly HashSet<string> _deletedNames;
    private readonly Dictionary<string, string> _deletedTables;
    private readonly IReadOnlySet<string> _globalNames;
    private readonly Dictionary<Guid, HashSet<string>> _localNames;

    internal WorkbookDeletedReferences(WorkbookDocument source, IReadOnlySet<Guid> removed, IEnumerable<string> order)
    {
        _removed = removed;
        _sheetOrder = order.ToArray();
        _positions = new(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < _sheetOrder.Length; index++) _positions.TryAdd(_sheetOrder[index], index);
        var sheets = source.Sheets.Where(sheet => removed.Contains(sheet.Id)).ToArray();
        _deletedNames = sheets.Select(sheet => sheet.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _deletedTables = sheets.SelectMany(sheet => sheet.Tables)
            .ToDictionary(table => table.Name, _ => "#REF!", StringComparer.OrdinalIgnoreCase);
        _globalNames = source.DefinedNames.Where(name => name.WorksheetId is null).Select(name => name.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _localNames = source.DefinedNames.Where(name => name.WorksheetId.HasValue).GroupBy(name => name.WorksheetId!.Value)
            .ToDictionary(group => group.Key, group => group.Select(name => name.Name).Concat(_globalNames).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    internal bool DeletesSheet(string name) => _deletedNames.Contains(name);

    internal string Rewrite(string formula, Guid? scope) =>
        WorkbookReferences.RemapTableTokens(WorkbookReferences.RewriteSheetQualifiers(formula, Resolve), _deletedTables,
            scope is { } id && _localNames.TryGetValue(id, out var names) ? names : _globalNames);

    internal WorkbookDocument Project(WorkbookDocument book)
    {
        var connections = book.DataConnections;
        if (connections.Any(item => _removed.Contains(item.Definition.WorksheetId)))
            connections = connections.RemoveAll(item => _removed.Contains(item.Definition.WorksheetId));
        var revised = book.DefinedNames.Where(name => name.WorksheetId is not { } id || !_removed.Contains(id)).Select(name =>
        {
            var formula = Rewrite(name.Formula, name.WorksheetId);
            return formula == name.Formula ? name : name with { Formula = formula };
        }).ToImmutableArray();
        return book with
        {
            Sheets = [.. book.Sheets.Where(sheet => !_removed.Contains(sheet.Id)).Select(sheet =>
            {
                var updated = WorkbookReferences.RewriteWorksheetFormulas(sheet, formula => Rewrite(formula, sheet.Id));
                foreach (var id in _removed) updated = WorksheetAdvancedFilters.WithoutSheet(updated, id);
                return updated;
            })],
            DefinedNames = revised.SequenceEqual(book.DefinedNames) ? book.DefinedNames : revised,
            DataConnections = connections
        };
    }

    private WorkbookReferences.SheetQualifierEdit? Resolve(string first, string? last)
    {
        bool removesFirst = _deletedNames.Contains(first);
        bool removesLast = last is not null && _deletedNames.Contains(last);
        if (!removesFirst && !removesLast) return null;
        if (last is null || !_positions.TryGetValue(first, out int start) || !_positions.TryGetValue(last, out int end))
            return new(null);

        int direction = start <= end ? 1 : -1;
        while (start != end && _deletedNames.Contains(_sheetOrder[start])) start += direction;
        while (start != end && _deletedNames.Contains(_sheetOrder[end])) end -= direction;
        return _deletedNames.Contains(_sheetOrder[start]) ? new(null) :
            new(_sheetOrder[start], start == end ? null : _sheetOrder[end]);
    }
}
