using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class ExcelPersonalViewTests
{
    private static readonly CellRange Scope = new(new(0, 0), new(4, 1));
    private static WorksheetFilter Region(string region) => new(Scope, [new(0, new WorksheetValueFilter([region]))]);
    private static Worksheet Sales() => Worksheet.Create("订单") with
    {
        Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("区域")).Add(new(0, 1), new("金额"))
            .Add(new(1, 0), new("华南")).Add(new(1, 1), new("126")).Add(new(2, 0), new("华东")).Add(new(2, 1), new("210"))
            .Add(new(3, 0), new("华南")).Add(new(3, 1), new("158")).Add(new(4, 0), new("华东")).Add(new(4, 1), new("228"))
    };

    private static long Revision(WorksSession session) => session.GetSnapshot().Revision;
    private static Cell? Value(WorksSession session, int row, int col = 1) =>
        ExcelSdk.GetDocument(session).Sheets[0].Cells.GetValueOrDefault(new(row, col));
    private static void Write(WorksSession session, string actor, int row, string input, int col = 1)
    {
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        session.ApplyCommands(new(session.DocumentId, Revision(session), Guid.NewGuid(), actor,
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(row, col), new(input)))]));
    }

    [Fact]
    public async Task TwoWindowsFilterIndependentlyWithoutTouchingTheWorkbookOrUndoHistory()
    {
        var sheet = Sales() with { AutoFilter = Region("华南"), ManuallyHiddenRows = [3] };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var original = session.GetSnapshot();
        var mine = ExcelSdk.CreatePersonalView(session, sheet.Id, "我的订单");
        var other = ExcelSdk.CreatePersonalView(session, sheet.Id, "对账");
        mine = ExcelSdk.SetPersonalFilter(session, mine, Region("华东"));
        var east = ExcelSdk.GetPersonalRows(session, mine);
        Assert.Equal(new[] { 1, 3 }, east.HiddenRows);
        Assert.Equal(new[] { 2, 3, 4 }, ExcelSdk.GetPersonalRows(session, other).HiddenRows);
        var all = ExcelSdk.SetPersonalFilter(session, mine, null);
        Assert.Equal(new[] { 3 }, ExcelSdk.GetPersonalRows(session, all).HiddenRows);
        Assert.Equal(east.HiddenRows.ToArray(), ExcelSdk.GetPersonalRows(session, mine.Rename("盘点")).HiddenRows);
        Assert.Same(original, session.GetSnapshot());
        Assert.False(session.Undo());
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Jalium.Works.Engine.DocumentFormat.Xlsx);
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new("personal.xlsx"));
        var restored = ExcelSdk.GetDocument(reopened);
        Assert.Equal(new[] { 2, 3, 4 }, new WorkbookCalculation(restored).GetRowVisibility(restored.Sheets[0].Id).HiddenRows);
    }

    [Fact]
    public async Task TableProfilesTrackNewValuesProtectTheirScopesAndRejectForeignBooks()
    {
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", Scope, [new("区域"), new("金额")]);
        var sheet = Sales() with { Tables = [table] };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var view = ExcelSdk.CreatePersonalView(session, sheet.Id, "区域");
        var east = ExcelSdk.SetPersonalFilter(session, view, Region("华东"), table.Id);
        Assert.Equal(new[] { 1, 3 }, ExcelSdk.GetPersonalRows(session, east).FilteredRows);
        Assert.Empty(ExcelSdk.GetDocument(session).Sheets[0].Tables[0].FilterColumns);
        Write(session, "peer", 3, "华东", 0);
        Assert.Equal(new[] { 1 }, ExcelSdk.GetPersonalRows(session, east).FilteredRows);
        Assert.Empty(ExcelSdk.GetPersonalRows(session, ExcelSdk.SetPersonalFilter(session, east, null, table.Id)).FilteredRows);
        Assert.Throws<ArgumentException>(() => ExcelSdk.SetPersonalFilter(session, east, Region("华南"), Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => view.Rename(" "));
        await using var other = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.GetPersonalRows(other, east));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ExcelSdk.GetPersonalRows(session, east, cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task RenamingATableColumnAtTheSameAddressInvalidatesAProfile()
    {
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", Scope, [new("区域"), new("金额")]);
        var sheet = Sales() with { Tables = [table] };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var east = ExcelSdk.SetPersonalFilter(session, ExcelSdk.CreatePersonalView(session, sheet.Id, "区域"),
            Region("华东"), table.Id);
        var revised = table with { Columns = table.Columns.SetItem(0, new("业务线")) };
        session.ApplyCommands(new(session.DocumentId, Revision(session), Guid.NewGuid(), "peer", [new SetWorkbookTable(sheet.Id, revised)]));
        Assert.Throws<EditConflictException>(() => ExcelSdk.GetPersonalRows(session, east));
        Assert.Equal("业务线", ExcelSdk.GetDocument(session).Sheets[0].Tables.Single().Columns[0].Title);
    }

    [Fact]
    public async Task ChangedHeaderOrProtectionCannotSilentlyRetargetFilters()
    {
        var sheet = Sales();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var view = ExcelSdk.SetPersonalFilter(session, ExcelSdk.CreatePersonalView(session, sheet.Id, "我的"), Region("华南"));
        Write(session, "peer", 0, "省份", 0);
        Assert.Throws<EditConflictException>(() => ExcelSdk.GetPersonalRows(session, view));
        Assert.True(session.Undo());
        session.ApplyCommands(new(session.DocumentId, Revision(session), Guid.NewGuid(), "owner", [new SetWorksheetProtection(sheet.Id, new())]));
        var snapshot = session.GetSnapshot();
        Assert.Throws<SpreadsheetProtectionException>(() => ExcelSdk.GetPersonalRows(session, view));
        Assert.Same(snapshot, session.GetSnapshot());
    }

    [Fact]
    public async Task IndividualUndoAndRedoCanCrossIndependentTransactionsInBothDirections()
    {
        var sheet = Sales();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        Write(session, "ana", 1, "101");
        Write(session, "ben", 2, "102");
        Write(session, "ana", 3, "103");
        Write(session, "cat", 4, "104");
        Assert.True(ExcelSdk.UndoCellEdit(session, "ana", Revision(session)));
        Assert.Equal("158", Value(session, 3)?.Input);
        Assert.True(ExcelSdk.UndoCellEdit(session, "ana", Revision(session)));
        Assert.Equal("126", Value(session, 1)?.Input);
        Assert.Equal("102", Value(session, 2)?.Input);
        Assert.Equal("104", Value(session, 4)?.Input);
        Assert.False(ExcelSdk.UndoCellEdit(session, "ana", Revision(session)));
        Assert.True(ExcelSdk.UndoCellEdit(session, "ben", Revision(session)));
        Assert.Equal("210", Value(session, 2)?.Input);
        Assert.True(ExcelSdk.RedoCellEdit(session, "ana", Revision(session)));
        Assert.Equal("101", Value(session, 1)?.Input);
        Assert.Equal("210", Value(session, 2)?.Input);
        Assert.True(ExcelSdk.RedoCellEdit(session, "ana", Revision(session)));
        Assert.True(ExcelSdk.RedoCellEdit(session, "ben", Revision(session)));
        Assert.Equal("103", Value(session, 3)?.Input);
        Assert.Equal("102", Value(session, 2)?.Input);
        Assert.Equal("104", Value(session, 4)?.Input);
        Assert.True(session.Undo());
        Assert.Equal("210", Value(session, 2)?.Input);
        Assert.Equal("104", Value(session, 4)?.Input);
    }

    [Theory]
    [InlineData("300")]
    [InlineData("126")]
    public async Task LaterWritesToTheSameCellAreNotRemovedOrRecreated(string later)
    {
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [Sales()]));
        Write(session, "ana", 1, "101");
        long earlier = Revision(session);
        Write(session, "ben", 1, later);
        var snapshot = session.GetSnapshot();
        Assert.Throws<WorksSdkException>(() => ExcelSdk.UndoCellEdit(session, "ana", earlier));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.UndoCellEdit(session, "ana", Revision(session)));
        Assert.Same(snapshot, session.GetSnapshot());
        Assert.Equal(later, Value(session, 1)?.Input);
        Assert.True(ExcelSdk.UndoCellEdit(session, "ben", Revision(session)));
        Assert.Equal("101", Value(session, 1)?.Input);
        Assert.True(ExcelSdk.UndoCellEdit(session, "ana", Revision(session)));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.RedoCellEdit(session, "ben", Revision(session)));
        Assert.Equal("126", Value(session, 1)?.Input);
        Assert.True(ExcelSdk.RedoCellEdit(session, "ana", Revision(session)));
        Assert.True(ExcelSdk.RedoCellEdit(session, "ben", Revision(session)));
        Assert.Equal(later, Value(session, 1)?.Input);
    }

    [Fact]
    public async Task NonCellTransactionsAndProtectionChangesAreBarriers()
    {
        var sheet = Sales();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        Write(session, "ana", 1, "101");
        session.ApplyCommands(new(session.DocumentId, Revision(session), Guid.NewGuid(), "ben",
            [new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 2)]));
        var snapshot = session.GetSnapshot();
        Assert.Throws<WorksSdkException>(() => ExcelSdk.UndoCellEdit(session, "ana", Revision(session)));
        Assert.Same(snapshot, session.GetSnapshot());
        Assert.Equal("101", Value(session, 3)?.Input);
        session.ApplyCommands(new(session.DocumentId, Revision(session), Guid.NewGuid(), "ben",
            [new SetWorksheetProtection(sheet.Id, new())]));
        Assert.False(ExcelSdk.UndoCellEdit(session, "ana", Revision(session)));
        Assert.False(ExcelSdk.RedoCellEdit(session, "ana", Revision(session)));
    }

    [Fact]
    public void PresenceOverlapRequiresSameRevisionSheetAndValidPeerSelection()
    {
        var sheet = Guid.NewGuid();
        var self = Guid.NewGuid();
        var location = new RemoteCellPresence(sheet, 3, 0, 6, 3, 6, 3);
        var peer = new RemotePresenceParticipant(Guid.NewGuid(), "同事", 2, RemotePresenceMode.Active, RemoteLinkAccess.Edit, 8, location);
        var presence = new RemotePresenceSnapshot(8, self, 60, [peer, peer, peer with { Id = self },
            peer with { Id = Guid.NewGuid(), Revision = 7 },
            peer with { Id = Guid.NewGuid(), Location = location with { SheetId = Guid.NewGuid() } },
            peer with { Id = Guid.NewGuid(), Location = location with { Left = -1 } }]);
        Assert.Equal(peer, Assert.Single(ExcelSdk.GetSelectionOverlaps(presence, 8, sheet, Scope)));
        Assert.Empty(ExcelSdk.GetSelectionOverlaps(presence, 7, sheet, Scope));
        Assert.Empty(ExcelSdk.GetSelectionOverlaps(presence, 8, sheet, new(new(7, 1), new(12, 3))));
    }

    [Fact]
    public void RemoteInsertAndCellUpdateSurviveSelectiveUndoAndRedo()
    {
        var sheet = Sales();
        var book = WorkbookCoordinateHistory.Initialize(new(Guid.NewGuid(), [sheet]), new string('A', 64));
        var session = DocumentSession.FromDocument(book);
        session.AcknowledgeStoredSnapshot(session.Snapshot);
        SetCells Edit(int row, string input) => new(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(row, 1), new(input)));
        session.Execute(new EditCommand(Guid.NewGuid(), book.Id, session.Snapshot.Revision, "ana", Edit(1, "410")));
        session.Execute(new EditCommand(Guid.NewGuid(), book.Id, session.Snapshot.Revision, "ben", Edit(2, "420")));
        session.AcknowledgeStoredSnapshot(session.Snapshot);
        var remote = DocumentSession.FromDocument(session.Snapshot.Document);
        remote.Execute(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 1));
        remote.Execute(Edit(1, "620"));
        var pull = session.PrepareSharedHeadUpdate(session.Snapshot, remote.Snapshot.Document, CancellationToken.None);
        Assert.NotNull(pull);
        Assert.True(pull.Apply());
        Assert.False(pull.HistoryTrimmed);
        string Read(int row) => ((WorkbookDocument)session.Snapshot.Document).Sheets[0].Cells[new(row, 1)].Input;
        Assert.True(session.TraverseWorkbookCells("ana", session.Snapshot.Revision, false, default));
        Assert.Equal("620", Read(1));
        Assert.Equal("126", Read(2));
        Assert.Equal("420", Read(3));
        Assert.True(session.TraverseWorkbookCells("ana", session.Snapshot.Revision, true, default));
        Assert.Equal("620", Read(1));
        Assert.Equal("410", Read(2));
        Assert.Equal("420", Read(3));
    }

    [Fact]
    public async Task FilterCancellationAndInvalidCriteriaLeaveTheRevisionUntouched()
    {
        var sheet = Sales();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var view = ExcelSdk.CreatePersonalView(session, sheet.Id, "我的");
        var prior = session.GetSnapshot();
        var bad = new WorksheetFilter(Scope, [new(3, new WorksheetRankFilter(1))]);
        Assert.Throws<InvalidDataException>(() => ExcelSdk.SetPersonalFilter(session, view, bad));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ExcelSdk.UndoCellEdit(session, "ana", Revision(session), stop.Token));
        Assert.Same(prior, session.GetSnapshot());
    }
}
