using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorksheetSortGrantTests
{
    [Theory]
    [InlineData(true, true, false, WorksheetSortOrientation.Rows, null)]
    [InlineData(false, true, false, WorksheetSortOrientation.Rows, "G2")]
    [InlineData(false, false, false, WorksheetSortOrientation.Rows, "G2")]
    [InlineData(true, false, false, WorksheetSortOrientation.Rows, "B4")]
    [InlineData(true, false, true, WorksheetSortOrientation.Rows, null)]
    [InlineData(true, false, true, WorksheetSortOrientation.Columns, null)]
    [InlineData(false, false, false, WorksheetSortOrientation.Columns, "G2")]
    public async Task SortPreflightMatchesPerCellPermissionInRowMajorOrder(bool coverEast, bool coverMiddle,
        bool unlockMiddleCell, WorksheetSortOrientation orientation, string? firstLocked)
    {
        var grants = ImmutableArray.CreateBuilder<WorksheetEditableRange>();
        grants.Add(new("West", [Range("A1", "C3"), Range("A5", "C9")]));
        grants.Add(new("North", [Range("D1", "F3")]));
        grants.Add(new("South", [Range("D4", "E10")]));
        grants.Add(new("Southeast", [Range("F4", "G8")]));
        grants.Add(new("Bridge", [Range("C3", "D5")]));
        grants.Add(new("East", [Range(coverEast ? "G1" : "G3", "H3")]));
        grants.Add(new("Away from the sort", [Range("K2", "M9")]));
        grants.Add(new("Password required", [Range("G2", "G2")], new(LegacyHash: "83AF")));
        grants.Add(new("Identity required", [Range("B4", "B4")], SecurityDescriptor: "D:(A;;GA;;;BA)"));
        if (coverMiddle) grants.Add(new("Middle", [Range("A4", "B4")]));

        var sheet = Worksheet.Create("Permissions") with
        {
            Protection = new(AllowSort: true),
            EditableRanges = grants.ToImmutable(),
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("B2"), new("Zulu")).Add(Address("B5"), new("Alpha"))
        };
        if (unlockMiddleCell)
            sheet = sheet with { Cells = sheet.Cells.Add(Address("B4"), new("Open", Style: new() { Locked = false })) };

        var data = Range("B2", "G8");
        var uncovered = FirstLockedByCell(sheet, data);
        Assert.Equal(firstLocked, uncovered?.ToString());

        bool byColumn = orientation == WorksheetSortOrientation.Columns;
        var sort = new SortRows(sheet.Id, byColumn ? Range("A2", "G8") : Range("B1", "G8"), [new(1)], FirstRowIsHeader: !byColumn)
        {
            FirstColumnIsHeader = byColumn, Options = new(orientation)
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var before = session.GetSnapshot();

        var plan = await ExcelSdk.PreflightSortAsync(session, sort);

        Assert.Equal(data, plan.DataRange);
        if (uncovered is { } blocked)
        {
            Assert.Equal(WorksheetSortPreflightStatus.Blocked, plan.Status);
            Assert.Equal("WORKSHEET_PROTECTED", plan.Diagnostic?.Code);
            Assert.Equal(blocked.ToString(), plan.Diagnostic?.Location);
            Assert.Equal(new CellRange(blocked, blocked), plan.ConflictRange);
        }
        else
        {
            Assert.Equal(WorksheetSortPreflightStatus.Ready, plan.Status);
            Assert.Null(plan.ConflictRange);
        }
        Assert.Same(before, session.GetSnapshot());
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task DisjointGrantBandsCoverTheMaximumSortRange()
    {
        var data = new CellRange(new(1, 1), new(500, 500));
        Assert.Equal(SortRows.MaximumCells, data.Count);
        var grants = Enumerable.Range(0, 250).Select(index =>
        {
            int top = data.Top + index * 2;
            return new WorksheetEditableRange($"Rows {top + 1} and {top + 2}",
                [new(new(top, data.Left - 1), new(top + 1, data.Right + 1))]);
        }).ToImmutableArray();
        var sheet = Worksheet.Create("Permission bands") with { Protection = new(AllowSort: true), EditableRanges = grants };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var before = session.GetSnapshot();

        var plan = await ExcelSdk.PreflightSortAsync(session, new(sheet.Id, data, [new(data.Left)]));

        Assert.True(plan.IsReady);
        Assert.Equal(data, plan.DataRange);
        Assert.Same(before, session.GetSnapshot());
    }

    [Fact]
    public async Task ProtectedSortCanWriteGrantedVacanciesAndKeepsFormattingWithinItsCheckedRange()
    {
        var sheet = CommitExample();
        var cellsBefore = sheet.Cells;
        var sort = new SortRows(sheet.Id, Range("B1", "D4"), [new(1)], FirstRowIsHeader: true);
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var before = session.GetSnapshot();
        Assert.False(cellsBefore.ContainsKey(Address("C2")));
        Assert.False(cellsBefore.ContainsKey(Address("D4")));
        Assert.True(WorksheetProtectionPolicy.CanWriteCell(sheet, Address("C2")));
        Assert.True(WorksheetProtectionPolicy.CanWriteCell(sheet, Address("D4")));

        var expanded = sort with { Range = Range("B1", "E4") };
        var blocked = await ExcelSdk.PreflightSortAsync(session, expanded);
        Assert.Equal(WorksheetSortPreflightStatus.Blocked, blocked.Status);
        Assert.Equal("E2", blocked.Diagnostic?.Location);
        Assert.Equal("WORKSHEET_PROTECTED", Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySort(session, expanded)).Diagnostic.Code);
        Assert.Same(before, session.GetSnapshot());

        var approval = await ExcelSdk.PreflightSortAsync(session, sort);
        Assert.True(approval.IsReady);
        Assert.True(ExcelSdk.ApplySortWithPreflight(session, approval).Changed);
        var sorted = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal(new[] { "Alpha", "Echo", "Zulu" }, Enumerable.Range(1, 3).Select(row => sorted.Cells[new(row, 1)].Input));
        Assert.Equal("9", sorted.Cells[Address("C2")].Input);
        Assert.Equal("=C2+3", sorted.Cells[Address("D2")].Input);
        Assert.Equal("=C4+2", sorted.Cells[Address("D4")].Input);
        Assert.Null(sorted.Cells[Address("C2")].Style);
        Assert.Null(sorted.Cells[Address("D4")].Style);
        foreach (var address in new[] { Address("C3"), Address("D2"), Address("D3") })
            Assert.Equal(cellsBefore[address].Style, sorted.Cells[address].Style);
        Assert.Equal(cellsBefore[Address("E2")], sorted.Cells[Address("E2")]);
        Assert.Equal(Range("B2", "D4"), sorted.SortState?.Range);

        var saved = session.GetSnapshot();
        var outside = new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("E2"), new("Outside change")));
        var denied = Assert.Throws<WorksSdkException>(() =>
            session.ApplyCommands(new(session.DocumentId, saved.Revision, Guid.NewGuid(), "protected-sort-grants", [outside])));
        Assert.Equal("WORKSHEET_PROTECTED", denied.Diagnostic.Code);
        Assert.Equal("E2", denied.Diagnostic.Location);
        Assert.Same(saved, session.GetSnapshot());
    }

    [Fact]
    public async Task ProtectedSortGrantDoesNotPermitMovingRichFormatting()
    {
        var sheet = CommitExample();
        var source = Address("B2");
        var rich = new WorksheetRichText([new("Zulu", new(Bold: true))]);
        sheet = sheet with { Cells = sheet.Cells.SetItem(source, sheet.Cells[source].WithRichText(rich)) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var before = session.GetSnapshot();
        var sort = new SortRows(sheet.Id, Range("B1", "D4"), [new(1)], FirstRowIsHeader: true);

        var denied = Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySort(session, sort));

        Assert.Equal("WORKSHEET_PROTECTED", denied.Diagnostic.Code);
        Assert.Equal("B4", denied.Diagnostic.Location);
        Assert.Same(before, session.GetSnapshot());
        Assert.False(session.Undo());
    }

    private static CellAddress? FirstLockedByCell(Worksheet sheet, CellRange data)
    {
        for (int row = data.Top; row <= data.Bottom; row++)
        for (int column = data.Left; column <= data.Right; column++)
        {
            var address = new CellAddress(row, column);
            if (!WorksheetProtectionPolicy.CanWriteCell(sheet, address)) return address;
        }
        return null;
    }

    private static Worksheet CommitExample()
    {
        var red = new CellStyle(Fill: "#EECCAA");
        var blue = new CellStyle(Fill: "#AACCFF");
        return Worksheet.Create("Orders") with
        {
            Protection = new(AllowSort: true),
            EditableRanges =
            [
                new("West", [Range("A2", "B6")]),
                new("Top", [Range("C1", "D3")]),
                new("Bottom", [Range("C4", "D6")]),
                new("Overlap", [Range("B3", "C4")]),
                new("Restricted east", [Range("E1", "E6")], SecurityDescriptor: "D:(A;;GA;;;BA)")
            ],
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("B1"), new("Region")).Add(Address("C1"), new("Units")).Add(Address("D1"), new("Total"))
                .Add(Address("B2"), new("Zulu")).Add(Address("D2"), new("=C2+2", Style: red))
                .Add(Address("B3"), new("Alpha")).Add(Address("C3"), new("9", CellValueKind.Number, blue))
                .Add(Address("D3"), new("=C3+3", Style: blue))
                .Add(Address("B4"), new("Echo")).Add(Address("E2"), new("Outside"))
        };
    }

    private static CellRange Range(string start, string end) => new(Address(start), Address(end));

    private static CellAddress Address(string value) =>
        CellAddress.TryParse(value, out var address) ? address : throw new ArgumentException(value);
}
