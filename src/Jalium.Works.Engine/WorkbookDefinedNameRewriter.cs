namespace Jalium.Works.Engine;

internal sealed class WorkbookDefinedNameRewriter
{
    private readonly Dictionary<(Guid? Scope, string Name), WorkbookDefinedName> _definitions;
    private readonly Dictionary<string, Guid> _sheetIds;
    private readonly IReadOnlySet<string> _candidates;
    private readonly WorkbookDefinedName _previous;
    private readonly WorkbookDefinedName _renamed;
    private readonly string _qualifiedName;
    private readonly bool _canCaptureTable;

    internal WorkbookDefinedNameRewriter(WorkbookDocument before, WorkbookDefinedName previous, WorkbookDefinedName renamed)
    {
        _previous = previous;
        _renamed = renamed;
        _candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { previous.Name, renamed.Name };
        _definitions = before.DefinedNames.Where(name => _candidates.Contains(name.Name))
            .ToDictionary(name => WorkbookNames.Key(name.WorksheetId, name.Name));
        var scopes = _definitions.Keys.Select(key => key.Scope).ToHashSet();
        _sheetIds = before.Sheets.Where(sheet => scopes.Contains(sheet.Id))
            .ToDictionary(sheet => sheet.Name, sheet => sheet.Id, StringComparer.OrdinalIgnoreCase);
        _qualifiedName = renamed.WorksheetId is { } scope
            ? "'" + before.Sheets.First(sheet => sheet.Id == scope).Name.Replace("'", "''", StringComparison.Ordinal) + "'!" + renamed.Name
            : WorkbookNames.WorkbookQualifier + "!" + renamed.Name;
        _canCaptureTable = renamed.WorksheetId.HasValue && before.Sheets.SelectMany(sheet => sheet.Tables)
            .Any(table => SameName(table.Name, renamed.Name));
    }

    internal string Rewrite(string formula, Guid? contextSheetId, bool workbookNamesOnly = false)
    {
        if (!formula.Contains(_previous.Name, StringComparison.OrdinalIgnoreCase) &&
            !formula.Contains(_renamed.Name, StringComparison.OrdinalIgnoreCase))
            return formula;

        return WorkbookReferences.RewriteDefinedNameTokens(formula, _candidates, _renamed.Name, ReplaceReference);

        string? ReplaceReference(WorkbookReferences.DefinedNameToken reference)
        {
            WorkbookDefinedName? binding;
            if (reference.Scope is null)
                binding = (workbookNamesOnly || contextSheetId is null ? null : Lookup(contextSheetId, reference.Name)) ??
                    Lookup(null, reference.Name);
            else if (reference.Scope == WorkbookNames.WorkbookQualifier)
                binding = Lookup(null, reference.Name);
            else if (_sheetIds.TryGetValue(reference.Scope, out var explicitSheet))
                binding = Lookup(explicitSheet, reference.Name);
            else
                return null;

            if (binding?.Id == _previous.Id)
            {
                bool needsQualifier = reference.Scope is null &&
                    (reference.ReplacementIsShadowed ||
                        reference.IsCall && (!WorkbookCalculation.MayCallDefinedName(_renamed.Name) ||
                            WorkbookReferences.NativeFunctionName(_renamed.Name) != _renamed.Name) ||
                        _renamed.WorksheetId is null && !workbookNamesOnly && contextSheetId is not null &&
                            Lookup(contextSheetId, _renamed.Name) is not null);
                return needsQualifier ? _qualifiedName : _renamed.Name;
            }

            if (reference.Scope is not null || workbookNamesOnly || _renamed.WorksheetId is null ||
                _renamed.WorksheetId != contextSheetId || !SameName(reference.Name, _renamed.Name)) return null;

            // A renamed local definition can otherwise capture a previously unqualified workbook name or table.
            if (binding is { WorksheetId: null }) return WorkbookNames.WorkbookQualifier + "!" + reference.Name;
            if (binding is null && _canCaptureTable) return reference.Name + "[#Data]";
            return null;
        }
    }

    private WorkbookDefinedName? Lookup(Guid? scope, string name) => _definitions.GetValueOrDefault(WorkbookNames.Key(scope, name));

    private static bool SameName(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);
}
