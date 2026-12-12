using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>One group per distinct function, with a stable first visible location and no formula arguments.</summary>
public sealed record WorkbookFunctionUsage(string Name, WorkbookFunctionDefinition? Definition, int Calls,
    string Location, WorksheetFormulaCell? FirstCell, bool RequiresNewerVersion)
{
    public WorkbookFunctionSupport Support => Definition?.Support ?? WorkbookFunctionSupport.Unknown;
    public bool NeedsAttention => RequiresNewerVersion || Support != WorkbookFunctionSupport.Local;
}

public sealed record WorkbookFunctionReport(ExcelFunctionVersion Target, int FormulasChecked, int FormulasSkipped,
    ImmutableArray<WorkbookFunctionUsage> Functions)
{
    /// <summary>Compare the same revision against another release without scanning the workbook again.</summary>
    public WorkbookFunctionReport ForTarget(ExcelFunctionVersion target)
    {
        if (!Enum.IsDefined(target)) throw new ArgumentOutOfRangeException(nameof(target));
        if (target == Target) return this;
        return this with
        {
            Target = target,
            Functions = Order(Functions.Select(item => item with { RequiresNewerVersion = item.Definition?.MinimumVersion > target }))
        };
    }

    internal static ImmutableArray<WorkbookFunctionUsage> Order(IEnumerable<WorkbookFunctionUsage> functions) =>
        functions.OrderByDescending(item => item.RequiresNewerVersion)
            .ThenByDescending(item => item.Support)
            .ThenBy(item => item.Name, StringComparer.Ordinal).ToImmutableArray();
}

/// <summary>Static inspection. Never evaluates a formula, follows a link, or touches calculation caches.</summary>
public static class WorkbookFunctionCompatibility
{
    public static WorkbookFunctionReport Inspect(WorkbookDocument workbook,
        ExcelFunctionVersion target = ExcelFunctionVersion.Microsoft365, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        if (!Enum.IsDefined(target)) throw new ArgumentOutOfRangeException(nameof(target));
        cancellationToken.ThrowIfCancellationRequested();
        var scope = workbook.DefinedNames.Select(name => WorkbookNames.Key(name.WorksheetId, name.Name)).ToHashSet();
        var groups = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        int inspected = 0, skipped = 0;
        foreach (var sheet in workbook.Sheets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (address, cell) in sheet.Cells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!cell.IsFormula) continue;
                if (!sheet.IsVisible || !WorksheetProtectionPolicy.CanShowFormula(sheet, address))
                {
                    skipped++;
                    continue;
                }
                Count(cell.Input, sheet.Id, sheet.Name, address);
            }

            foreach (var rule in sheet.Validations)
            {
                Rule(rule.FirstFormula, "数据验证", rule.Range);
                Rule(rule.SecondFormula, "数据验证", rule.Range);
            }
            foreach (var rule in sheet.ConditionalFormats)
                WorksheetConditionalFormats.RewriteFormulas(rule.Condition, formula =>
                {
                    Rule(formula, "条件格式", rule.Areas[0]);
                    return formula;
                });
            foreach (var table in sheet.Tables)
                for (int column = 0; column < table.Columns.Length; column++)
                {
                    var field = table.Columns[column];
                    // Calculated columns and totals usually also have physical cells. Only count missing templates.
                    Template(field.CalculatedFormula, table.FirstDataRow);
                    Template(field.TotalsFormula, table.Range.Bottom);

                    void Template(string? formula, int row)
                    {
                        if (formula is null) return;
                        var address = new CellAddress(row, table.Range.Left + column);
                        if (sheet.Cells.GetValueOrDefault(address)?.IsFormula == true) return;
                        if (!sheet.IsVisible || sheet.Protection is not null) { skipped++; return; }
                        Count(formula, sheet.Id, table.Name + " · " + field.Title, null);
                    }
                }

            void Rule(string? formula, string type, CellRange range)
            {
                if (formula is null) return;
                if (!sheet.IsVisible || sheet.Protection is not null) { skipped++; return; }
                Count(formula, sheet.Id, sheet.Name + " · " + type, new CellAddress(range.Top, range.Left));
            }
        }

        var visible = workbook.Sheets.Where(sheet => sheet.IsVisible).Select(sheet => sheet.Id).ToHashSet();
        foreach (var name in workbook.DefinedNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name.Hidden || name.WorksheetId is { } id && !visible.Contains(id)) { skipped++; continue; }
            Count(name.Formula, name.WorksheetId, "名称 · " + name.Name, null);
        }

        var functions = groups.Values.Select(group => new WorkbookFunctionUsage(group.Name, group.Definition,
            group.Calls, group.Address is { } address ? $"{group.Source}!{address}" : group.Source,
            group.Address is { } cell && group.SheetId is { } id ? new WorksheetFormulaCell(id, cell) : null,
            group.Definition?.MinimumVersion > target));
        return new(target, inspected, skipped, WorkbookFunctionReport.Order(functions));

        void Count(string formula, Guid? sheetId, string source, CellAddress? address)
        {
            cancellationToken.ThrowIfCancellationRequested();
            inspected++;
            foreach (string name in WorkbookReferences.FunctionNames(formula))
            {
                if (IsUserFunction(name, sheetId, scope)) continue;
                if (!groups.TryGetValue(name, out var group))
                    groups.Add(name, new Group(name, sheetId, source, address));
                else
                {
                    group.Calls++;
                    if (address is { } current && (group.Address is null ||
                        sheetId == group.SheetId && current.CompareTo(group.Address.Value) < 0))
                    {
                        group.SheetId = sheetId;
                        group.Source = source;
                        group.Address = current;
                    }
                }
            }
        }
    }

    /// <summary>First unavailable call in one visible formula. For live status, without a workbook-wide scan.</summary>
    public static WorkbookFunctionUsage? InspectCell(WorkbookDocument workbook, Guid sheetId, CellAddress address)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == sheetId);
        if (sheet is not { IsVisible: true } || sheet.Cells.GetValueOrDefault(address) is not { IsFormula: true } cell ||
            !WorksheetProtectionPolicy.CanShowFormula(sheet, address)) return null;
        foreach (var name in WorkbookReferences.FunctionNames(cell.Input))
        {
            var definition = WorkbookFunctionCatalog.Find(name);
            if (definition?.Support is WorkbookFunctionSupport.Local or WorkbookFunctionSupport.Subset) continue;
            if (workbook.DefinedNames.Any(item => (item.WorksheetId is null || item.WorksheetId == sheetId) &&
                item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) && WorkbookCalculation.MayCallDefinedName(name)) continue;
            return new(definition?.Name ?? name.ToUpperInvariant(), definition, 1,
                $"{sheet.Name}!{address}", new(sheet.Id, address), false);
        }
        return null;
    }

    private static bool IsUserFunction(string name, Guid? sheetId, HashSet<(Guid? Scope, string Name)> scope) =>
        scope.Count != 0 && (scope.Contains(WorkbookNames.Key(sheetId, name)) || scope.Contains(WorkbookNames.Key(null, name))) &&
        WorkbookCalculation.MayCallDefinedName(name);

    private sealed class Group(string name, Guid? sheetId, string source, CellAddress? address)
    {
        internal readonly string Name = name.ToUpperInvariant();
        internal readonly WorkbookFunctionDefinition? Definition = WorkbookFunctionCatalog.Find(name);
        internal Guid? SheetId = sheetId;
        internal string Source = source;
        internal CellAddress? Address = address;
        internal int Calls = 1;
    }
}
