using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed record SetWorkbookName(WorkbookDefinedName Definition) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Definition is null ? [] : [Definition.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        ArgumentNullException.ThrowIfNull(Definition);
        var existing = workbook.DefinedNames.FirstOrDefault(name => name.Id == Definition.Id);
        if (existing == Definition)
            return workbook;
        if (existing is not null && (existing.WorksheetId != Definition.WorksheetId ||
            !string.Equals(existing.Name, Definition.Name, StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException("现有名称的标识和作用域需要保留。");
        var updated = existing is null ? workbook.DefinedNames.Add(Definition) : workbook.DefinedNames.Replace(existing, Definition);
        WorkbookNames.Validate(updated, workbook.Sheets);
        return workbook with { DefinedNames = updated };
    }
}

/// <summary>Renames a defined name and preserves references to its identity throughout the workbook.</summary>
public sealed record RenameWorkbookName(Guid NameId, string Name) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [NameId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.DefinedNames, name => name.Id == NameId);
        var previous = workbook.DefinedNames[index];
        if (previous.Name == Name) return workbook;
        if (!WorkbookNames.ValidName(Name) || Name.StartsWith("_xlnm.", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("指定的名称无效或为工作簿保留名称。");

        var definition = previous with { Name = Name };
        var names = workbook.DefinedNames.SetItem(index, definition);
        WorkbookNames.Validate(names, workbook.Sheets);
        var references = new WorkbookDefinedNameRewriter(workbook, previous, definition);
        names = names.Select(name =>
        {
            string formula = references.Rewrite(name.Formula, name.WorksheetId, workbookNamesOnly: name.WorksheetId is null);
            return formula == name.Formula ? name : name with { Formula = formula };
        }).ToImmutableArray();
        WorkbookNames.Validate(names, workbook.Sheets);
        return workbook with
        {
            DefinedNames = names,
            Sheets = RewriteSheets(workbook.Sheets, references.Rewrite)
        };
    }

    internal static ImmutableArray<Worksheet> RewriteSheets(ImmutableArray<Worksheet> sheets, Func<string, Guid?, bool, string> rewrite) =>
        [.. sheets.Select(sheet => WorkbookReferences.RewriteWorksheetFormulas(sheet, formula => rewrite(formula, sheet.Id, false)))];
}

public sealed record DeleteWorkbookName(Guid NameId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [NameId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.DefinedNames, name => name.Id == NameId);
        return workbook with { DefinedNames = workbook.DefinedNames.RemoveAt(index) };
    }
}

internal static class WorkbookNames
{
    internal const string WorkbookQualifier = "[0]";
    internal const int MaximumNames = 4096;
    internal const int MaximumFormulaLength = 8193;
    internal static (Guid? Scope, string Name) Key(Guid? scope, string name) => (scope, name.ToUpperInvariant());

    internal static bool Valid(WorkbookDefinedName definition)
        => definition.Id != Guid.Empty && ValidName(definition.Name) &&
           definition.Formula is { Length: > 1 and <= MaximumFormulaLength } formula && formula[0] == '=' &&
           !string.IsNullOrWhiteSpace(formula[1..]) && (definition.Comment is null || definition.Comment.Length <= 255);

    internal static bool ValidName(string? name)
    {
        if (name is not { Length: > 0 and <= 255 } || !(char.IsLetter(name[0]) || name[0] == '_') ||
            name.Any(character => !(char.IsLetterOrDigit(character) || character is '_' or '.')) ||
            CellAddress.TryParse(name, out _) || bool.TryParse(name, out _))
            return false;
        string normalized = name.ToUpperInvariant();
        if (normalized is "R" or "C") return false;
        if (normalized[0] != 'R') return true;
        int marker = normalized.IndexOf('C', 1);
        return marker <= 1 || marker == normalized.Length - 1 ||
            !normalized.AsSpan(1, marker - 1).ContainsOnlyDigits() || !normalized.AsSpan(marker + 1).ContainsOnlyDigits();
    }

    private static bool ContainsOnlyDigits(this ReadOnlySpan<char> text)
    {
        foreach (char character in text)
            if (!char.IsAsciiDigit(character))
                return false;
        return true;
    }

    internal static void Validate(ImmutableArray<WorkbookDefinedName> definitions, ImmutableArray<Worksheet> sheets)
    {
        if (definitions.IsDefault || definitions.Length > MaximumNames)
            throw new InvalidDataException("命名公式数量超出支持范围。");
        var sheetIds = sheets.Select(sheet => sheet.Id).ToHashSet();
        var ids = new HashSet<Guid>(sheetIds);
        var names = new HashSet<(Guid?, string)>();
        var tables = sheets.SelectMany(sheet => sheet.Tables).Select(table => table.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
            if (definition is null || !Valid(definition) ||
                definition.WorksheetId is { } id && !sheetIds.Contains(id) ||
                definition.WorksheetId is null && tables.Contains(definition.Name) ||
                !names.Add(Key(definition.WorksheetId, definition.Name)) || !ids.Add(definition.Id))
                throw new InvalidDataException("名称、作用域或引用无效，或者同一作用域已有同名定义。");
    }
}
