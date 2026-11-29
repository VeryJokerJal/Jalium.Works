using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public sealed record WorksheetClipboardDefinedName(WorkbookDefinedName Definition, string? SheetName, bool UsesSourceTable = false);
public sealed record WorksheetPastedName(Guid DefinitionId, string SourceName, string DestinationName, Guid? DestinationSheetId);

internal sealed class WorksheetClipboardNames
{
    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    private readonly WorkbookDocument _workbook;
    private readonly Worksheet _destination;
    private readonly WorksheetCellClipboard _clipboard;
    private readonly bool _grouped;
    private readonly bool _local;
    private readonly Dictionary<(string? Sheet, string Name), WorksheetClipboardDefinedName> _source;
    private readonly Dictionary<(string? Sheet, string Name), WorksheetClipboardDefinedName> _target;
    private readonly HashSet<string> _tokens;
    private readonly HashSet<string> _occupied;
    private readonly Dictionary<Guid, WorkbookDefinedName> _mapped = [];
    private readonly List<WorkbookDefinedName> _new = [];
    private readonly List<WorksheetPastedName> _changes = [];
    private readonly Guid _identity;
    private int _depth;

    internal WorksheetClipboardNames(WorkbookDocument workbook, Worksheet destination, WorksheetCellClipboard clipboard, bool grouped)
    {
        _workbook = workbook;
        _destination = destination;
        _clipboard = clipboard;
        _grouped = grouped;
        _local = clipboard.SourceWorkbookId == workbook.Id;
        _source = Index(clipboard.DefinedNames);
        _target = Index(Entries(workbook));
        _tokens = _source.Values.Concat(_target.Values).Select(item => item.Definition.Name).ToHashSet(NameComparer);
        _occupied = workbook.DefinedNames.Select(item => item.Name).Concat(workbook.Sheets.SelectMany(sheet => sheet.Tables).Select(table => table.Name))
            .ToHashSet(NameComparer);
        if (!_local && _source.Count != 0)
        {
            var recipe = new StringBuilder().Append(clipboard.SourceWorkbookId).Append(':').Append(destination.Id).Append(':').Append(grouped);
            foreach (var item in clipboard.DefinedNames.OrderBy(item => item.Definition.Id))
                recipe.Append('|').Append(item.Definition.Id).Append(':').Append(item.Definition.Hidden)
                    .Append(':').Append(item.Definition.Formula.Length).Append(':').Append(item.Definition.Formula)
                    .Append(':').Append(item.Definition.Comment?.Length).Append(':').Append(item.Definition.Comment);
            _identity = StableIds.From(workbook.Id.ToString("N"), recipe.ToString());
        }
    }

    internal IEnumerable<SetWorkbookName> Edits => _new.Select(definition => new SetWorkbookName(definition));
    internal ImmutableArray<WorksheetPastedName> Changes => [.. _changes];

    internal static ImmutableArray<WorksheetClipboardDefinedName> Capture(WorkbookDocument workbook, Worksheet sheet,
        ImmutableArray<WorksheetClipboardCell> cells, ImmutableArray<WorksheetConditionalFormat> rules)
    {
        if (workbook.DefinedNames.IsEmpty) return [];
        var available = Index(Entries(workbook));
        var names = available.Values.Select(item => item.Definition.Name).ToHashSet(NameComparer);
        var tables = workbook.Sheets.SelectMany(item => item.Tables).Select(table => table.Name).ToHashSet(NameComparer);
        var pending = new Queue<WorksheetClipboardDefinedName>();
        var captured = new Dictionary<Guid, WorksheetClipboardDefinedName>();
        foreach (var item in cells)
            if (item.Source is { IsFormula: true } cell) Include(cell.Input, sheet.Name);
        foreach (var rule in rules)
            if (rule.Condition is FormulaCondition condition) Include(condition.Formula, sheet.Name);
        while (pending.TryDequeue(out var item))
            Include(item.Definition.Formula, item.SheetName);
        return [.. captured.Values.OrderBy(item => item.Definition.Id).Select(item => item with
        {
            UsesSourceTable = WorkbookReferences.ClipboardNameReferences(item.Definition.Formula, tables)
                .Any(token => Find(available, item.SheetName, token) is null)
        })];

        void Include(string formula, string? context)
        {
            foreach (var token in WorkbookReferences.ClipboardNameReferences(formula, names))
            {
                var name = Find(available, context, token);
                if (name is not null && captured.TryAdd(name.Definition.Id, name)) pending.Enqueue(name);
            }
        }
    }

    internal string Rewrite(string formula) => Rewrite(formula, _clipboard.SourceSheetName, definition: false);

    private string Rewrite(string formula, string? context, bool definition)
    {
        if (!_local && definition && WorkbookReferences.ExplicitFormulaSheets(formula)
            .Any(sheet => sheet != WorkbookNames.WorkbookQualifier && !NameComparer.Equals(sheet, _clipboard.SourceSheetName)))
            throw new InvalidOperationException("源名称引用了选区以外的工作表。可粘贴计算值，或先复制相关工作表。");
        int start = 0;
        bool usesName = false;
        StringBuilder? result = null;
        foreach (var token in WorkbookReferences.ClipboardNameReferences(formula, _tokens))
        {
            var source = Find(_source, context, token);
            var target = Find(_target, _destination.Name, token);
            if (source is null)
            {
                if (target is not null)
                    throw new InvalidOperationException($"剪贴板中的名称「{token.Name}」没有可验证的源定义。可粘贴计算值。");
                continue;
            }
            usesName = true;
            string? replacement;
            if (_local)
            {
                var current = Find(_target, context, token);
                if (current?.Definition.Id != source.Definition.Id)
                    throw new InvalidOperationException($"源名称「{token.Name}」已删除或改用其他作用域。可粘贴计算值。");
                replacement = target?.Definition.Id == current.Definition.Id ? null : Qualify(current.SheetName, current.Definition.Name);
            }
            else
            {
                var imported = Import(source);
                replacement = Qualify(imported.WorksheetId is null ? null : _destination.Name, imported.Name);
            }
            if (replacement is null) continue;
            (result ??= new StringBuilder(formula.Length)).Append(formula.AsSpan(start, token.Start - start)).Append(replacement);
            start = token.End;
        }
        var rewritten = result is null ? formula : result.Append(formula.AsSpan(start)).ToString();
        if (_local || !definition && !usesName || _clipboard.SourceSheetName is not { } sourceSheet) return rewritten;
        return NameComparer.Equals(sourceSheet, _destination.Name)
            ? rewritten : WorkbookReferences.Rename(rewritten, sourceSheet, _destination.Name);
    }

    private WorkbookDefinedName Import(WorksheetClipboardDefinedName source)
    {
        var definition = source.Definition;
        if (_mapped.TryGetValue(definition.Id, out var already)) return already;
        if (source.SheetName is { } sheet && !NameComparer.Equals(sheet, _clipboard.SourceSheetName))
            throw new InvalidOperationException($"名称「{definition.Name}」属于选区以外的源工作表。可粘贴计算值。");
        if (source.UsesSourceTable || WorkbookReferences.NeedsSourceWorkbookForName(definition.Formula))
            throw new InvalidOperationException($"名称「{definition.Name}」依赖源工作簿中的表格或动态地址。可粘贴计算值。");
        if (_depth >= 128) throw new InvalidOperationException("源名称的依赖层级超出计算预算。可粘贴计算值。");
        Guid id = StableIds.From(_identity.ToString("N"), definition.Id.ToString("N"));
        var existing = _workbook.DefinedNames.FirstOrDefault(item => item.Id == id);
        Guid? targetScope = source.SheetName is not null || _grouped ? _destination.Id : null;
        string name = existing?.Name ?? ReserveName(definition.Name);
        var draft = definition with { Id = id, Name = name, WorksheetId = targetScope };
        _mapped.Add(definition.Id, draft);
        WorkbookDefinedName imported;
        _depth++;
        try { imported = draft with { Formula = Rewrite(definition.Formula, source.SheetName, definition: true) }; }
        finally { _depth--; }
        _mapped[definition.Id] = imported;
        if (existing is not null)
        {
            if (existing != imported) throw new InvalidOperationException($"目标中的复制名称「{existing.Name}」已修改。可粘贴计算值。");
        }
        else
        {
            if (!WorkbookNames.Valid(imported) || _workbook.DefinedNames.Length + _new.Count >= WorkbookNames.MaximumNames)
                throw new InvalidOperationException("粘贴后的名称或公式超出工作簿容量。");
            _new.Add(imported);
            _changes.Add(new(imported.Id, definition.Name, imported.Name, imported.WorksheetId));
        }
        return imported;
    }

    private string ReserveName(string requested)
    {
        if (_occupied.Add(requested)) return requested;
        for (int index = 2; ; index++)
        {
            string suffix = "_" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string name = requested[..Math.Min(requested.Length, 255 - suffix.Length)] + suffix;
            if (_occupied.Add(name)) return name;
        }
    }

    private static string Qualify(string? scope, string name) => scope is null
        ? WorkbookNames.WorkbookQualifier + "!" + name
        : "'" + scope.Replace("'", "''", StringComparison.Ordinal) + "'!" + name;

    private static WorksheetClipboardDefinedName? Find(
        Dictionary<(string? Sheet, string Name), WorksheetClipboardDefinedName> names,
        string? context, WorkbookReferences.ClipboardNameReference token)
    {
        string key = token.Name.ToUpperInvariant();
        if (token.Scope == WorkbookNames.WorkbookQualifier) return names.GetValueOrDefault((null, key));
        if (token.Scope is { } sheet) return names.GetValueOrDefault((sheet.ToUpperInvariant(), key));
        return (context is null ? null : names.GetValueOrDefault((context.ToUpperInvariant(), key))) ?? names.GetValueOrDefault((null, key));
    }

    private static Dictionary<(string? Sheet, string Name), WorksheetClipboardDefinedName> Index(IEnumerable<WorksheetClipboardDefinedName> source) =>
        source.ToDictionary(item => (item.SheetName?.ToUpperInvariant(), item.Definition.Name.ToUpperInvariant()));

    private static IEnumerable<WorksheetClipboardDefinedName> Entries(WorkbookDocument workbook)
    {
        var titles = workbook.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
        return workbook.DefinedNames.Select(definition => new WorksheetClipboardDefinedName(definition,
            definition.WorksheetId is { } id ? titles[id] : null));
    }
}
