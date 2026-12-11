using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorksheetSortPreflightTests
{
    [Fact]
    public async Task ApprovedProtectedSortMovesCompleteRowsAndKeepsFormattingAtEachAddress()
    {
        var workbook = Example();
        var sheet = workbook.Sheets[0];
        var sort = Request(sheet);
        await using var session = ExcelSdk.FromDocument(workbook);
        var before = session.GetSnapshot();
        bool dirty = session.IsDirty;

        var approval = await ExcelSdk.PreflightSortAsync(session, sort);

        Assert.Equal(WorksheetSortPreflightStatus.Ready, approval.Status);
        Assert.True(approval.IsReady);
        Assert.Null(approval.Diagnostic);
        Assert.Equal((before.Revision, sheet.Id, sort.Range, (CellRange?)Range("A2", "C4")),
            (approval.Revision, approval.SheetId, approval.RequestedRange, approval.DataRange));
        Assert.Same(before, session.GetSnapshot());
        Assert.Equal(dirty, session.IsDirty);
        Assert.False(session.Undo());
        Assert.False(session.Redo());

        Guid operation = Guid.NewGuid();
        var applied = ExcelSdk.ApplySortWithPreflight(session, approval, operation);
        Assert.True(applied.Changed);
        Assert.Equal(before.Revision + 1, applied.Revision);
        var after = session.GetSnapshot();
        Assert.Equal(applied, ExcelSdk.ApplySortWithPreflight(session, approval, operation));
        Assert.Same(after, session.GetSnapshot());

        var sorted = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal("Region", sorted.Cells[Address("A1")].Input);
        Assert.Equal(new[] { ("Alpha", "9", "=B2*3"), ("Alpha", "8", "=B3*4"), ("Zulu", "3", "=B4*2") },
            Enumerable.Range(1, 3).Select(row =>
                (sorted.Cells[new(row, 0)].Input, sorted.Cells[new(row, 1)].Input, sorted.Cells[new(row, 2)].Input)));
        Assert.Equal(Range("A2", "C4"), sorted.SortState!.Range);
        foreach (var (address, cell) in sheet.Cells)
            Assert.Equal(cell.Style, sorted.Cells[address].Style);

        var noChanges = await ExcelSdk.PreflightSortAsync(session, sort with { Range = Range("A1", "C2") });
        Assert.Equal(WorksheetSortPreflightStatus.NoChanges, noChanges.Status);
        Assert.False(noChanges.IsReady);
        Assert.Equal("SORT_NOTHING_TO_SORT", noChanges.Diagnostic?.Code);
        Assert.Equal("SORT_NOTHING_TO_SORT",
            Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySortWithPreflight(session, noChanges)).Diagnostic.Code);
        Assert.Same(after, session.GetSnapshot());
        Assert.True(session.Undo());
        Assert.Same(workbook, session.GetSnapshot().Document);
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task ProtectedAndMergedSortsReturnTheirExistingDiagnosticsBeforeEdit()
    {
        var workbook = Example();
        var sheet = workbook.Sheets[0];
        var lockedAddress = Address("B3");
        var original = sheet.Cells[lockedAddress];
        var locked = sheet with { Cells = sheet.Cells.SetItem(lockedAddress, original with { Style = original.Style! with { Locked = true } }) };
        await AssertBlocked(locked, "WORKSHEET_PROTECTED", "B3", Range("B3", "B3"));

        var merged = sheet with
        {
            Protection = null,
            Merges = [new(Guid.NewGuid(), Range("B3", "C3"))],
            Cells = sheet.Cells.Remove(Address("C3"))
        };
        await AssertBlocked(merged, "MERGED_CELL_CONFLICT", "B3:C3", Range("B3", "C3"));

        async Task AssertBlocked(Worksheet target, string code, string location, CellRange conflictRange)
        {
            await using var session = ExcelSdk.FromDocument(workbook with { Sheets = [target] });
            var sort = Request(target);
            var before = session.GetSnapshot();

            var approval = await ExcelSdk.PreflightSortAsync(session, sort);
            Assert.Equal(WorksheetSortPreflightStatus.Blocked, approval.Status);
            Assert.False(approval.IsReady);
            Assert.Equal(code, approval.Diagnostic?.Code);
            Assert.Equal(location, approval.Diagnostic?.Location);
            Assert.Equal(conflictRange, approval.ConflictRange);
            Assert.Equal(code, Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySortWithPreflight(session, approval)).Diagnostic.Code);
            Assert.Equal(code, Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySort(session, sort)).Diagnostic.Code);
            Assert.Same(before, session.GetSnapshot());
            Assert.False(session.Undo());
        }
    }

    [Fact]
    public async Task FilteredRecordsRejectPartialColumnsBeforeReordering()
    {
        var workbook = Example();
        var sheet = workbook.Sheets[0];
        var filter = new WorksheetFilter(Range("A1", "C4"), [new(0, new WorksheetValueFilter(["Alpha"]))]);
        var filtered = sheet with { Protection = null, AutoFilter = filter };
        await using var session = ExcelSdk.FromDocument(workbook with { Sheets = [filtered] });
        var before = session.GetSnapshot();

        var partial = Request(sheet) with { Range = Range("A1", "B4") };
        var blocked = await ExcelSdk.PreflightSortAsync(session, partial);
        Assert.Equal(WorksheetSortPreflightStatus.Blocked, blocked.Status);
        Assert.Equal("SORT_FILTER_RANGE", blocked.Diagnostic?.Code);
        Assert.Equal(filter.Range, blocked.ConflictRange);
        Assert.Equal("SORT_FILTER_RANGE",
            Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySort(session, partial)).Diagnostic.Code);

        var complete = await ExcelSdk.PreflightSortAsync(session, Request(sheet));
        Assert.True(complete.IsReady);
        Assert.Same(before, session.GetSnapshot());
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task ApprovalRejectsForeignSessionsAndEditsMadeAfterPreflight()
    {
        var workbook = Example();
        var sheet = workbook.Sheets[0];
        await using var session = ExcelSdk.FromDocument(workbook);
        await using var foreign = ExcelSdk.FromDocument(workbook);
        var approval = await ExcelSdk.PreflightSortAsync(session, Request(sheet));
        var foreignBefore = foreign.GetSnapshot();

        Assert.Equal("REVISION_CONFLICT",
            Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySortWithPreflight(foreign, approval)).Diagnostic.Code);
        Assert.Same(foreignBefore, foreign.GetSnapshot());
        Assert.False(foreign.Undo());

        session.ApplyCommands(new(session.DocumentId, approval.Revision, Guid.NewGuid(), "sort-preflight-test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("A2"), new("Aardvark")))]));
        var edited = session.GetSnapshot();
        var historical = await ExcelSdk.PreflightSortAsync(session, Request(sheet), revision: approval.Revision);
        Assert.Equal(approval.Revision, historical.Revision);
        Assert.True(historical.IsReady);
        Assert.Equal("REVISION_CONFLICT",
            Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySortWithPreflight(session, approval)).Diagnostic.Code);
        Assert.Same(edited, session.GetSnapshot());
        var current = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal("Aardvark", current.Cells[Address("A2")].Input);
        Assert.Null(current.SortState);
    }

    [Fact]
    public async Task ReadOnlyAndCanceledRequestsDoNotChangeTheWorkbook()
    {
        var workbook = Example();
        var sort = Request(workbook.Sheets[0]);
        await using var created = ExcelSdk.FromDocument(workbook);
        var initial = created.GetSnapshot();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExcelSdk.PreflightSortAsync(created, sort, cancellationToken: cancellation.Token));
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.Same(initial, created.GetSnapshot());

        using var package = new MemoryStream();
        await created.SaveCopyAsync(package, Engine.DocumentFormat.Works);
        package.Position = 0;
        await using var readOnly = await ExcelSdk.OpenAsync(package, new WorksOpenOptions("orders.jwork", ReadOnly: true));
        var before = readOnly.GetSnapshot();
        var approval = await ExcelSdk.PreflightSortAsync(readOnly, sort with { SheetId = ExcelSdk.GetDocument(readOnly).Sheets[0].Id });
        Assert.Equal(WorksheetSortPreflightStatus.ReadOnly, approval.Status);
        Assert.False(approval.IsReady);
        Assert.Equal("PERMISSION_DENIED", approval.Diagnostic?.Code);
        Assert.Equal("PERMISSION_DENIED",
            Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySortWithPreflight(readOnly, approval)).Diagnostic.Code);
        Assert.Same(before, readOnly.GetSnapshot());
    }

    private static WorkbookDocument Example()
    {
        var sheet = Worksheet.Create("Orders");
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        cells[Address("A1")] = new("Region");
        cells[Address("B1")] = new("Units");
        cells[Address("C1")] = new("Total");

        AddRow(1, "Zulu", "3", "=B2*2", "#EECCAA");
        AddRow(2, "Alpha", "9", "=B3*3", "#AACCFF");
        AddRow(3, "Alpha", "8", "=B4*4", "#CCEEAA");

        return new(Guid.NewGuid(), [sheet with { Cells = cells.ToImmutable(), Protection = new(AllowSort: true) }]);

        void AddRow(int row, string region, string units, string formula, string fill)
        {
            var style = new CellStyle(Fill: fill) { Locked = false };
            cells[new(row, 0)] = new(region, Style: style);
            cells[new(row, 1)] = new(units, CellValueKind.Number, style);
            cells[new(row, 2)] = new(formula, Style: style);
        }
    }

    private static SortRows Request(Worksheet sheet) => new(sheet.Id, Range("A1", "C4"), [new(0)], FirstRowIsHeader: true);
    private static CellRange Range(string first, string last) => new(Address(first), Address(last));

    private static CellAddress Address(string value) =>
        CellAddress.TryParse(value, out var address) ? address : throw new ArgumentException(value);
}
