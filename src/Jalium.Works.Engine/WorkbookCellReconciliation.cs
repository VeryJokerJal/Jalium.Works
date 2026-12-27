using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jalium.Works.Engine;

/// <summary>Rebases individually authored cell changes over the actual address operations of a shared workbook.</summary>
internal static class WorkbookCellReconciliation
{
    internal static WorkbookDocument Merge(WorkbookDocument baseline, WorkbookDocument draft, WorkbookDocument head,
        CancellationToken token = default)
    {
        if (!WorkbookCoordinateHistory.TryBetween(baseline, head, out var steps) ||
            !WorkbookCoordinateHistory.TryBetween(baseline, draft, out var local) || !local.IsEmpty ||
            !baseline.Sheets.Select(sheet => sheet.Id).SequenceEqual(draft.Sheets.Select(sheet => sheet.Id)))
            throw Conflict("无法确认此草稿的行列位置，或草稿包含本机结构调整。");

        var changes = CellChanges(baseline, draft, token);
        var reproduced = Apply(baseline, changes);
        if (!EqualModel(WithoutViewport(reproduced), WithoutViewport(draft)))
            throw Conflict("草稿还有单元格之外的修改，需要核对后合并。");

        var baseSheets = baseline.Sheets.ToDictionary(sheet => sheet.Id);
        var headSheets = head.Sheets.ToDictionary(sheet => sheet.Id);
        var writes = ImmutableArray.CreateBuilder<SetCells>();
        bool? sameNames = null;
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            if (!headSheets.TryGetValue(change.SheetId, out var shared) || shared.IsChartSheet)
                throw Conflict("修改所在的工作表已被移除。");
            var original = baseSheets[change.SheetId];
            var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
            foreach (var (address, desired) in change.Values)
            {
                token.ThrowIfCancellationRequested();
                var prior = WithoutCache(original.Cells.GetValueOrDefault(address));
                bool changesValue = Content(prior) != Content(desired);
                if (changesValue && desired is { IsFormula: true } && !(sameNames ??= SameReferenceNames(baseline, head)))
                    throw Conflict("工作表、名称或表的标识已变化，请核对公式引用。");
                var moved = address;
                var source = desired;
                foreach (var step in steps)
                {
                    if (!TryMove(step.Edit, original.Id, moved, out var destination))
                        throw Conflict("单元格所在的行列已删除，或其位置无法可靠追踪。");
                    prior = Rewrite(prior, original.Name, moved, destination, step.Edit);
                    source = Rewrite(source, original.Name, moved, destination, step.Edit);
                    moved = destination;
                }

                var current = shared.Cells.GetValueOrDefault(moved);
                var next = MergeCell(prior, source, current, shared.Name, moved);
                if (WithoutCache(current) != WithoutCache(next))
                    cells.Add(moved, next);
            }
            if (cells.Count != 0) writes.Add(new(shared.Id, cells.ToImmutable()));
        }
        return Apply(head, writes.ToImmutable());
    }

    // Only for the in-session, cell-only undo chain, which is already in one coordinate space.
    // A later edit to the same cell must never be erased, even if its value happens to equal the old value.
    internal static WorkbookDocument ReplayIndependent(WorkbookDocument basis, WorkbookDocument change,
        WorkbookDocument head, CancellationToken token)
    {
        if (basis.Id != head.Id || change.Id != basis.Id || basis.Coordinates?.Revision != change.Coordinates?.Revision ||
            basis.Coordinates?.Revision != head.Coordinates?.Revision ||
            !basis.Sheets.Select(sheet => sheet.Id).SequenceEqual(change.Sheets.Select(sheet => sheet.Id)) ||
            !basis.Sheets.Select(sheet => sheet.Id).SequenceEqual(head.Sheets.Select(sheet => sheet.Id)))
            throw Conflict("工作表结构已变化，无法确认编辑位置。");
        var edits = CellChanges(basis, change, token);
        foreach (var edit in edits)
        {
            token.ThrowIfCancellationRequested();
            var prior = basis.Sheets.First(item => item.Id == edit.SheetId);
            var now = head.Sheets.First(item => item.Id == edit.SheetId);
            foreach (var address in edit.Values.Keys)
            {
                token.ThrowIfCancellationRequested();
                if (WithoutCache(prior.Cells.GetValueOrDefault(address)) != WithoutCache(now.Cells.GetValueOrDefault(address)))
                    throw CellConflict(now.Name, address);
            }
        }
        if (edits.IsEmpty || !EqualModel(WithoutViewport(Apply(basis, edits)), WithoutViewport(change)))
            throw Conflict("事务包含超出单元格范围的修改，无法拆分。");
        return Apply(head, edits);
    }

    internal static bool TryMove(ImmutableArray<WorkbookCoordinateStep> steps, Guid sheet, CellAddress address,
        out CellAddress destination)
    {
        destination = address;
        foreach (var step in steps)
            if (!TryMove(step.Edit, sheet, destination, out destination)) return false;
        return true;
    }

    private static bool TryMove(WorkbookCoordinateEdit edit, Guid sheet, CellAddress address, out CellAddress destination)
    {
        destination = address;
        switch (edit)
        {
            case WorkbookUnknownCoordinates:
                return false;
            case WorkbookSortBoundary boundary when boundary.SheetId == sheet && boundary.Range.Contains(address):
                return false;
            case WorkbookAxisChange axis when axis.SheetId == sheet:
                var move = axis.Structure;
                if (move.MoveCoordinate(move.Coordinate(address)) is not { } target) return false;
                destination = move.At(address, target);
                break;
            case WorkbookRangeSort sort when sort.SheetId == sheet && sort.Range.Contains(address):
                destination = sort.Translate(address);
                break;
        }
        return true;
    }

    private static Cell? Rewrite(Cell? cell, string sourceSheet, CellAddress start, CellAddress end, WorkbookCoordinateEdit edit)
    {
        if (cell is not { IsFormula: true }) return cell;
        string input = cell.Input;
        switch (edit)
        {
            case WorkbookAxisChange axis:
                if (!WorkbookReferences.CanRemapNativeStructureFormula(input))
                    throw Conflict("公式含有需要核对的跨表区域引用。");
                input = WorkbookReferences.RewriteStructure(input, sourceSheet, axis.Name, axis.Structure);
                break;
            case WorkbookRangeSort when start != end:
                input = WorkbookReferences.Relocate(input, end.Row - start.Row, end.Column - start.Column);
                break;
        }
        return input == cell.Input ? cell : cell with { Input = input, ImportedCache = null, ImportedCacheKind = null };
    }

    private static Cell? MergeCell(Cell? prior, Cell? proposed, Cell? current, string sheet, CellAddress address)
    {
        var oldValue = Content(prior);
        var localValue = Content(proposed);
        var headValue = Content(current);
        var style = current?.Style;
        if (prior?.Style != proposed?.Style)
        {
            if (style != prior?.Style && style != proposed?.Style) throw CellConflict(sheet, address);
            style = proposed?.Style;
        }
        if (localValue != oldValue)
        {
            if (headValue != oldValue && headValue != localValue) throw CellConflict(sheet, address);
            return WithoutCache(new Cell(localValue.Input, localValue.Kind, style)
                { RichValue = localValue.Data, RichText = proposed?.RichText });
        }
        return current is null ? WithoutCache(new Cell("", Style: style)) : current with { Style = style };
    }

    private static (string Input, CellValueKind Kind, WorksheetRichValue? Data) Content(Cell? cell) =>
        (cell?.Input ?? "", cell?.ValueKind ?? CellValueKind.Auto, cell?.RichValue);

    private static Cell? WithoutCache(Cell? cell)
    {
        if (cell is null || cell is { Input.Length: 0, ValueKind: CellValueKind.Auto, Style: null }) return null;
        return cell is { ImportedCache: null, ImportedCacheKind: null } ? cell
            : cell with { ImportedCache = null, ImportedCacheKind = null };
    }

    private static ImmutableArray<SetCells> CellChanges(WorkbookDocument before, WorkbookDocument after, CancellationToken token)
    {
        var result = ImmutableArray.CreateBuilder<SetCells>();
        for (int index = 0; index < before.Sheets.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var basis = before.Sheets[index];
            var draft = after.Sheets[index];
            if (ReferenceEquals(basis.Cells, draft.Cells)) continue;
            var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
            foreach (var (address, cell) in draft.Cells)
            {
                var stored = WithoutCache(cell);
                if (WithoutCache(basis.Cells.GetValueOrDefault(address)) != stored) edits.Add(address, stored);
            }
            foreach (var (address, cell) in basis.Cells)
                if (!draft.Cells.ContainsKey(address) && WithoutCache(cell) is not null) edits.Add(address, null);
            if (edits.Count != 0) result.Add(new(basis.Id, edits.ToImmutable()));
        }
        return result.ToImmutable();
    }

    private static WorkbookDocument Apply(WorkbookDocument book, ImmutableArray<SetCells> edits)
    {
        if (edits.IsEmpty) return book;
        try { return (WorkbookDocument)new SetWorkbookCells(edits).ApplyChecked(book); }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            throw Conflict("合并后的单元格不符合工作表的保护、验证或区域规则。");
        }
    }

    private static bool SameReferenceNames(WorkbookDocument left, WorkbookDocument right) =>
        left.Sheets.Select(sheet => (sheet.Id, sheet.Name)).SequenceEqual(right.Sheets.Select(sheet => (sheet.Id, sheet.Name))) &&
        left.DefinedNames.Select(name => (name.Id, name.WorksheetId, name.Name))
            .SequenceEqual(right.DefinedNames.Select(name => (name.Id, name.WorksheetId, name.Name))) &&
        left.Sheets.SelectMany(sheet => sheet.Tables.Select(table => (sheet.Id, table.Id, table.Name)))
            .SequenceEqual(right.Sheets.SelectMany(sheet => sheet.Tables.Select(table => (sheet.Id, table.Id, table.Name)))) &&
        TableColumnNames(left).SequenceEqual(TableColumnNames(right));

    private static IEnumerable<(Guid Table, string Name)> TableColumnNames(WorkbookDocument book) =>
        book.Sheets.SelectMany(sheet => sheet.Tables)
            .SelectMany(table => table.Columns.Select(column => (table.Id, column.Title)));

    private static WorkbookDocument WithoutViewport(WorkbookDocument book) => book with
    {
        TabSelection = null, AdditionalWindows = [], PrimaryWindowBounds = null, PrimaryWindowId = Guid.Empty,
        PrimaryWindowVisibility = default, Coordinates = null,
        Sheets = [.. book.Sheets.Select(sheet => sheet with
        {
            Viewport = null, AutomaticRowHeights = null,
            SplitView = sheet.SplitView is { } split ? new(split.ColumnSplitTwips, split.RowSplitTwips) : null,
            Cells = sheet.Cells.Select(pair => (pair.Key, Cell: WithoutCache(pair.Value)))
                .Where(pair => pair.Cell is not null).ToImmutableDictionary(pair => pair.Key, pair => pair.Cell!)
        })]
    };

    internal static bool EqualModel(WorkbookDocument first, WorkbookDocument second) =>
        ReferenceEquals(first, second) || Hash(first).AsSpan().SequenceEqual(Hash(second));

    private static byte[] Hash(WorkbookDocument model)
    {
        using var algorithm = SHA256.Create();
        using var output = new CryptoStream(Stream.Null, algorithm, CryptoStreamMode.Write);
        JsonSerializer.Serialize(output, (OfficeDocument)model, DocumentJson.Default.OfficeDocument);
        output.FlushFinalBlock();
        return algorithm.Hash!;
    }

    private static EditConflictException CellConflict(string sheet, CellAddress address) =>
        Conflict($"{sheet} 的 {address} 有另一位协作者的修改。");

    private static EditConflictException Conflict(string details) => new(details);
}
