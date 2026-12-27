using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum WorksheetCopyNameKind { Worksheet, Table, PivotTable, DataConnection, DefinedNameScope }

public sealed record WorksheetCopyNameChange(WorksheetCopyNameKind Kind, Guid OriginalId, Guid CopyId, string Original, string Copy);

public sealed record WorksheetCopyPreview(Guid SheetId, string Name, int Position, ImmutableArray<WorksheetCopyNameChange> NameChanges)
{
    public int NativeDrawingCount { get; init; }
}

/// <summary>Copies a worksheet into the same workbook. An omitted position inserts after the source.</summary>
public sealed record CopyWorksheet(Guid SourceSheetId, Guid NewSheetId, string? RequestedName = null,
    Guid? BeforeSheetId = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SourceSheetId, NewSheetId];

    public WorksheetCopyPreview Preview(WorkbookDocument workbook) => Prepare(workbook).Preview;

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var workbook = WorksheetManagement.Workbook(document);
        var plan = Prepare(workbook);
        var source = plan.Source;
        var copy = source with
        {
            Id = NewSheetId,
            Name = plan.Preview.Name,
            Tables = plan.Tables,
            Validations = [.. source.Validations.Select(rule => rule with { Id = Identity("validation", rule.Id) })],
            ConditionalFormats = [.. source.ConditionalFormats.Select(rule => rule with { Id = Identity("condition", rule.Id) })],
            Merges = [.. source.Merges.Select(merge => merge with { Id = Identity("merge", merge.Id) })],
            ArrayFormulas = [.. source.ArrayFormulas.Select(array => array with { Id = Identity("array", array.Id) })],
            DataTables = [.. source.DataTables.Select(table => table with { Id = Identity("dataTable", table.Id) })],
            ScenarioSet = source.ScenarioSet is { } scenarios ? scenarios with
            {
                Items = [.. scenarios.Items.Select(item => item with { Id = Identity("scenario", item.Id) })],
                CurrentId = scenarios.CurrentId is { } current ? Identity("scenario", current) : null,
                ShownId = scenarios.ShownId is { } shown ? Identity("scenario", shown) : null
            } : null,
            Charts = [.. source.Charts.Select(chart => chart with
            {
                Id = Identity("chart", chart.Id),
                Pivot = chart.Pivot is { } link && link.SheetId == SourceSheetId
                    ? link with { SheetId = NewSheetId, PivotId = Identity("pivot", link.PivotId) } : chart.Pivot,
                Series = [.. chart.Series.Select(series => series with { Id = Identity("series:" + chart.Id.ToString("N"), series.Id) })]
            })],
            Drawings = [.. source.Drawings.Select(item => item with { Id = Identity("drawing", item.Id) })],
            DrawingPassthrough = [.. source.DrawingPassthrough.Select(item => item with { Id = Identity("nativeDrawing", item.Id) })],
            EmbeddedObjects = [.. source.EmbeddedObjects.Select(item => item with { Id = Identity("embedded", item.Id), VerifiedLink = false })],
            PivotTables = plan.Pivots,
            SparklineGroups = [.. source.SparklineGroups.Select(group => group with
            {
                Id = Identity("sparkline", group.Id),
                Members = [.. group.Members.Select(member => member with { SourceSheetId = Redirect(member.SourceSheetId) })]
            })],
            AdvancedFilter = source.AdvancedFilter is { } filter ? filter with
            {
                Criteria = RedirectRange(filter.Criteria), ExtractHeaders = RedirectRange(filter.ExtractHeaders)
            } : null,
            Notes = source.Notes.ToImmutableDictionary(pair => pair.Key, pair => pair.Value with { Id = Identity("note", pair.Value.Id) }),
            CommentThreads = source.CommentThreads.ToImmutableDictionary(pair => pair.Key, pair => new WorksheetCommentThread(CopyMessage(pair.Value.Root))
            {
                Replies = [.. pair.Value.Replies.Select(CopyMessage)]
            })
        };
        copy = WorkbookReferences.RewriteWorksheetFormulas(copy, plan.References.Rewrite);
        var result = workbook with
        {
            Sheets = workbook.Sheets.Insert(plan.Preview.Position, copy),
            DefinedNames = plan.DefinedNames.IsEmpty ? workbook.DefinedNames : workbook.DefinedNames.AddRange(plan.DefinedNames),
            DataConnections = plan.Connections.IsEmpty ? workbook.DataConnections : workbook.DataConnections.AddRange(plan.Connections)
        };
        DocumentValidation.Validate(result);
        WorkbookCellEdits.KeepStructuralBase(workbook, result);
        WorkbookWorksheetChanges.RecordCopy(workbook, result, new(source, copy,
            workbook.Sheets.ToImmutableDictionary(sheet => sheet.Id, sheet => sheet.Name),
            plan.DefinedNames, plan.Preview.NameChanges, plan.References));
        return result;
    }

    private sealed record CopyPlan(Worksheet Source, WorksheetCopyPreview Preview, WorksheetCopyReferences References,
        ImmutableArray<WorkbookTable> Tables, ImmutableArray<WorkbookPivotTable> Pivots,
        ImmutableArray<WorkbookDefinedName> DefinedNames, ImmutableArray<WorkbookDataConnection> Connections);

    private CopyPlan Prepare(WorkbookDocument workbook)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        WorksheetProtectionPolicy.CheckCommand(workbook, this);
        if (NewSheetId == Guid.Empty || workbook.Sheets.Any(sheet => sheet.Id == NewSheetId))
            throw new InvalidDataException("工作表副本需要新的标识。");
        if (workbook.Sheets.Length >= WorksheetManagement.MaximumSheets)
            throw new InvalidOperationException("工作簿已达到工作表容量。");
        int index = WorksheetManagement.Index(workbook, SourceSheetId);
        int destination = BeforeSheetId is { } before ? WorksheetManagement.Index(workbook, before) : index + 1;
        var source = workbook.Sheets[index];
        string requested = RequestedName ?? source.Name;
        if (!WorksheetManagement.ValidName(requested))
            throw new InvalidDataException("工作表副本名称无效。");
        var sheetNames = workbook.Sheets.Select(sheet => sheet.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name = UniqueName(requested, WorksheetManagement.MaximumNameLength, sheetNames, sheet: true);
        var changes = ImmutableArray.CreateBuilder<WorksheetCopyNameChange>();
        changes.Add(new(WorksheetCopyNameKind.Worksheet, source.Id, NewSheetId, source.Name, name));

        var tableNames = workbook.Sheets.SelectMany(sheet => sheet.Tables).Select(table => table.Name)
            .Concat(workbook.DefinedNames.Select(definition => definition.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tables = source.Tables.Select(table =>
        {
            string tableName = UniqueName(table.Name, 255, tableNames);
            Guid id = Identity("table", table.Id);
            renamed.Add(table.Name, tableName);
            changes.Add(new(WorksheetCopyNameKind.Table, table.Id, id, table.Name, tableName));
            return table with { Id = id, Name = tableName };
        }).ToImmutableArray();

        var definitions = workbook.DefinedNames.Where(definition => definition.WorksheetId == source.Id).ToList();
        var localNames = definitions.Select(definition => definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copiedNames = definitions.Select(definition => CopyName(definition, Rewrite(definition.Formula))).ToImmutableArray().ToBuilder();
        var globalNames = workbook.DefinedNames.Where(definition => definition.WorksheetId is null).Select(item => item.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var globals = workbook.DefinedNames.Where(definition => definition.WorksheetId is null && !localNames.Contains(definition.Name))
            .Select(definition => (Original: definition, Formula: RewriteInScope(definition.Formula, globalNames))).ToArray();
        var dependents = globals.SelectMany(item => WorkbookReferences.CopiedNameDependencies(item.Original.Formula, globalNames)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(dependency => (Dependency: dependency, item.Original.Name)))
            .ToLookup(item => item.Dependency, item => item.Name, StringComparer.OrdinalIgnoreCase);
        var copiedGlobals = globals.Where(item => item.Formula != item.Original.Formula).Select(item => item.Original.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(copiedGlobals);
        while (pending.TryDequeue(out string? dependency))
            foreach (var dependent in dependents[dependency])
                if (copiedGlobals.Add(dependent)) pending.Enqueue(dependent);
        var targetNames = new HashSet<string>(localNames, StringComparer.OrdinalIgnoreCase);
        targetNames.UnionWith(copiedGlobals);
        for (int i = 0; i < copiedNames.Count; i++)
            copiedNames[i] = copiedNames[i] with { Formula = WorkbookReferences.QualifyCopiedNames(copiedNames[i].Formula, targetNames, name) };
        var sharedGlobals = new HashSet<string>(globalNames, StringComparer.OrdinalIgnoreCase);
        sharedGlobals.ExceptWith(copiedGlobals);
        foreach (var (global, rewritten) in globals)
        {
            if (!copiedGlobals.Contains(global.Name)) continue;
            string formula = WorkbookReferences.QualifyCopiedNames(rewritten, sharedGlobals, WorkbookNames.WorkbookQualifier);
            var scoped = CopyName(global, WorkbookReferences.QualifyCopiedNames(formula, copiedGlobals, name));
            copiedNames.Add(scoped);
            changes.Add(new(WorksheetCopyNameKind.DefinedNameScope, global.Id, scoped.Id, global.Name, scoped.Name));
        }

        var pivotNames = workbook.Sheets.SelectMany(sheet => sheet.PivotTables).Select(pivot => pivot.Definition.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pivots = source.PivotTables.Select(pivot =>
        {
            var definition = pivot.Definition;
            string pivotName = UniqueName(definition.Name, 255, pivotNames);
            Guid id = Identity("pivot", definition.Id);
            changes.Add(new(WorksheetCopyNameKind.PivotTable, definition.Id, id, definition.Name, pivotName));
            return pivot with { Definition = definition with { Id = id, Name = pivotName, Source = definition.Source with { SheetId = Redirect(definition.Source.SheetId) } } };
        }).ToImmutableArray();

        var connectionNames = workbook.DataConnections.Select(connection => connection.Definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var connections = workbook.DataConnections.Where(connection => connection.Definition.WorksheetId == source.Id).Select(connection =>
        {
            var definition = connection.Definition;
            string connectionName = UniqueName(definition.Name, 255, connectionNames);
            Guid id = Identity("connection", definition.Id);
            changes.Add(new(WorksheetCopyNameKind.DataConnection, definition.Id, id, definition.Name, connectionName));
            return connection with { Definition = definition with { Id = id, Name = connectionName, WorksheetId = NewSheetId } };
        }).ToImmutableArray();

        var preview = new WorksheetCopyPreview(NewSheetId, name, destination, changes.ToImmutable())
        {
            NativeDrawingCount = source.DrawingPassthrough.Length
        };
        return new(source, preview, new(source.Name, name, renamed, localNames),
            tables, pivots, copiedNames.ToImmutable(), connections);

        string Rewrite(string formula) => RewriteInScope(formula, localNames);
        string RewriteInScope(string formula, IReadOnlySet<string> definitionsInScope) =>
            WorkbookReferences.RemapTableTokens(WorkbookReferences.Rename(formula, source.Name, name), renamed, definitionsInScope);
        WorkbookDefinedName CopyName(WorkbookDefinedName definition, string formula) =>
            definition with { Id = Identity("name", definition.Id), WorksheetId = NewSheetId, Formula = formula };
    }

    private Guid Identity(string kind, Guid id) => CopyIdentity(NewSheetId, kind, id);
    internal static Guid CopyIdentity(Guid sheet, string kind, Guid id) =>
        StableIds.From(sheet.ToString("N"), kind + ":" + id.ToString("N"));
    private Guid Redirect(Guid id) => id == SourceSheetId ? NewSheetId : id;
    private WorksheetRangeAddress? RedirectRange(WorksheetRangeAddress? area) =>
        area is { } address ? address with { SheetId = Redirect(address.SheetId) } : null;

    private WorksheetCommentMessage CopyMessage(WorksheetCommentMessage message) => message with
    {
        Id = Identity("comment", message.Id),
        ParentId = message.ParentId is { } parent ? Identity("comment", parent) : null,
        Mentions = [.. message.Mentions.Select(mention => mention with { Id = Identity("mention", mention.Id) })]
    };

    private static string UniqueName(string requested, int maximum, HashSet<string> occupied, bool sheet = false)
    {
        if (occupied.Add(requested)) return requested;
        for (int index = 2; ; index++)
        {
            string number = index.ToString(CultureInfo.InvariantCulture);
            string suffix = sheet ? " (" + number + ")" : "_" + number;
            int length = Math.Min(requested.Length, maximum - suffix.Length);
            if (length < requested.Length && char.IsHighSurrogate(requested[length - 1])) length--;
            string proposed = requested[..length].TrimEnd() + suffix;
            if (occupied.Add(proposed)) return proposed;
        }
    }
}
