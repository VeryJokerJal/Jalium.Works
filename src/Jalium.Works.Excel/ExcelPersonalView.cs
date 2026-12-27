using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>
/// An immutable, window-local filter profile. It has no command, storage or sharing side effects.
/// Retain it in the host's own user context, outside the workbook and shared edit stream.
/// </summary>
public sealed class ExcelPersonalView
{
    private readonly Guid? _coordinates;
    private readonly ImmutableDictionary<Guid, (CellRange Range, ImmutableArray<WorkbookTableColumn> Columns)> _tableScopes;
    private readonly ImmutableDictionary<int, string> _headers;

    internal ExcelPersonalView(WorkbookDocument book, Worksheet sheet, string name)
    {
        if (!sheet.IsVisible || sheet.IsChartSheet) throw new InvalidOperationException("需要可见的工作表。");
        WorkbookId = book.Id;
        SheetId = sheet.Id;
        Id = Guid.NewGuid();
        Name = ValidateName(name);
        _coordinates = book.Coordinates?.Revision;
        Filter = sheet.AutoFilter;
        _headers = ReadHeaders(sheet, Filter);
        _tableScopes = sheet.Tables.ToImmutableDictionary(table => table.Id, table => (table.FilterRange, table.Columns));
        TableFilters = sheet.Tables.ToImmutableDictionary(table => table.Id, table => table.FilterColumns);
    }

    private ExcelPersonalView(ExcelPersonalView source, string name, WorksheetFilter? filter,
        ImmutableDictionary<int, string> headers, ImmutableDictionary<Guid, ImmutableArray<WorksheetFilterColumn>> tables)
    {
        WorkbookId = source.WorkbookId;
        SheetId = source.SheetId;
        Id = source.Id;
        _coordinates = source._coordinates;
        _tableScopes = source._tableScopes;
        Name = ValidateName(name);
        Filter = filter;
        _headers = headers;
        TableFilters = tables;
    }

    public Guid WorkbookId { get; }
    public Guid SheetId { get; }
    public Guid Id { get; }
    public string Name { get; }
    public WorksheetFilter? Filter { get; }
    public ImmutableDictionary<Guid, ImmutableArray<WorksheetFilterColumn>> TableFilters { get; }

    public ExcelPersonalView Rename(string name) => new(this, name, Filter, _headers, TableFilters);

    private static string ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 48 || name.Any(char.IsControl))
            throw new ArgumentException("请填写 1 至 48 个字符的视图名称。", nameof(name));
        return name.Trim();
    }

    private static ImmutableDictionary<int, string> ReadHeaders(Worksheet sheet, WorksheetFilter? filter) =>
        filter is null ? ImmutableDictionary<int, string>.Empty : filter.Columns.ToImmutableDictionary(
            item => filter.Range.Left + item.Column,
            item => sheet.Cells.GetValueOrDefault(new(filter.Range.Top, filter.Range.Left + item.Column))?.Input ?? "");

    internal ExcelPersonalView WithFilter(WorkbookDocument book, Guid? tableId, WorksheetFilter? filter)
    {
        var sheet = Resolve(book);
        WorksheetFilters.Validate(filter, tableId is null ? sheet.ManuallyHiddenRows : []);
        ExcelPersonalView updated;
        if (tableId is { } id)
        {
            if (!_tableScopes.TryGetValue(id, out var scope) || filter is not null && filter.Range != scope.Range)
                throw new ArgumentException("筛选条件与表格范围不匹配。", nameof(tableId));
            updated = new(this, Name, Filter, _headers, TableFilters.SetItem(id, filter?.Columns ?? []));
        }
        else
        {
            if (filter is null && sheet.Protection is { AllowFilter: true } && sheet.AutoFilter is { } existing)
                filter = existing with { Columns = [] };
            updated = new(this, Name, filter, ReadHeaders(sheet, filter), TableFilters);
        }
        updated.ProjectSheet(book);
        return updated;
    }

    private Worksheet Resolve(WorkbookDocument book)
    {
        if (book.Id != WorkbookId || book.Sheets.FirstOrDefault(sheet => sheet.Id == SheetId) is not { IsVisible: true, IsChartSheet: false } sheet)
            throw new InvalidOperationException("个人视图所属的工作表不可用。");
        if (_coordinates != book.Coordinates?.Revision || sheet.Tables.Length != _tableScopes.Count ||
            sheet.Tables.Any(table => !_tableScopes.TryGetValue(table.Id, out var scope) ||
                table.FilterRange != scope.Range || table.Columns != scope.Columns &&
                !table.Columns.Select(column => column.Title).SequenceEqual(scope.Columns.Select(column => column.Title))) ||
            Filter is { } filter && _headers.Any(pair =>
                (sheet.Cells.GetValueOrDefault(new(filter.Range.Top, pair.Key))?.Input ?? "") != pair.Value))
            throw new EditConflictException("表头或行列结构已变化，请重新创建此视图。");
        return sheet;
    }

    internal Worksheet ProjectSheet(WorkbookDocument book)
    {
        var sheet = Resolve(book);
        WorksheetFilters.Validate(Filter, sheet.ManuallyHiddenRows);
        if (!WorksheetFilters.Equal(sheet.AutoFilter, Filter))
            WorksheetProtectionPolicy.CheckCommand(book, new SetWorksheetFilter(sheet.Id, Filter));
        var tables = sheet.Tables;
        for (int index = 0; index < tables.Length; index++)
        {
            var table = tables[index];
            var conditions = TableFilters[table.Id];
            if (table.FilterColumns == conditions || WorksheetFilters.Equal(
                new(table.FilterRange, table.FilterColumns), new(table.FilterRange, conditions))) continue;
            WorksheetProtectionPolicy.CheckCommand(book, new SetWorkbookTableFilter(sheet.Id, table.Id, conditions));
            WorksheetFilters.Validate(new(table.FilterRange, conditions), []);
            tables = tables.SetItem(index, table with
            {
                FilterColumns = conditions, ShowFilterButtons = table.ShowFilterButtons || !conditions.IsEmpty
            });
        }
        // Advanced filters, slicers, manually hidden rows and collapsed groups still apply in a personal view.
        var result = sheet with { AutoFilter = Filter, Tables = tables };
        WorksheetFilters.CheckBudget(result);
        return result;
    }

    internal (Worksheet Sheet, WorksheetRowVisibility Rows) Project(WorkbookDocument book, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var sheet = ProjectSheet(book);
        int index = DocumentValidation.IndexOf(book.Sheets, source => source.Id == SheetId);
        var temporary = book with { Sheets = book.Sheets.SetItem(index, sheet) };
        var rows = new WorkbookCalculation(temporary).GetRowVisibility(SheetId, token);
        if (!rows.IsComplete) throw new InvalidOperationException("个人筛选超出计算预算，请缩小范围。");
        return (sheet, rows);
    }
}

public static partial class ExcelSdk
{
    /// <summary>Participants with a visible selection in the same shared revision. Overlap is advisory, not an edit lock.</summary>
    public static ImmutableArray<RemotePresenceParticipant> GetSelectionOverlaps(RemotePresenceSnapshot presence,
        long sharedRevision, Guid sheetId, CellRange selection)
    {
        ArgumentNullException.ThrowIfNull(presence);
        if (!selection.Start.IsValid || !selection.End.IsValid || sheetId == Guid.Empty)
            throw new ArgumentException("需要有效的工作表和选区。");
        if (presence.Revision != sharedRevision || presence.Participants.IsDefaultOrEmpty) return [];
        return [.. presence.Participants.Where(peer => peer.Id != presence.SelfId && peer.Revision == sharedRevision &&
            IntersectsSelection(peer, sheetId, selection)).DistinctBy(peer => peer.Id)];
    }

    internal static bool IntersectsSelection(RemotePresenceParticipant peer, Guid sheetId, CellRange selection) =>
        peer.Location is RemoteCellPresence cells && cells.HasValidBounds() && cells.SheetId == sheetId &&
        cells.Top <= selection.Bottom && cells.Bottom >= selection.Top && cells.Left <= selection.Right && cells.Right >= selection.Left;

    public static ExcelPersonalView CreatePersonalView(WorksSession session, Guid sheetId, string name, long? revision = null)
    {
        var book = GetDocument(session, revision);
        return new(book, SheetForOutline(book, sheetId), name);
    }

    public static ExcelPersonalView SetPersonalFilter(WorksSession session, ExcelPersonalView view,
        WorksheetFilter? filter, Guid? tableId = null, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view.WithFilter(GetDocument(session, revision), tableId, filter);
    }

    public static WorksheetRowVisibility GetPersonalRows(WorksSession session, ExcelPersonalView view, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view.Project(GetDocument(session, revision), cancellationToken).Rows;
    }

    /// <summary>Undo an actor's latest cell transaction. Resolve actor IDs from the host's authenticated context.</summary>
    public static bool UndoCellEdit(WorksSession session, string actorId, long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.TraverseWorkbookCells(actorId, expectedRevision, false, cancellationToken);
    }

    /// <summary>Redo the actor's most recently undone cell transaction while retaining other actors' edits.</summary>
    public static bool RedoCellEdit(WorksSession session, string actorId, long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.TraverseWorkbookCells(actorId, expectedRevision, true, cancellationToken);
    }
}
