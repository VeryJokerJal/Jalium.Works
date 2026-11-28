using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;

namespace Jalium.Works.Tests;

public sealed class WorksheetSelectionTests
{
    [Fact]
    public void SelectionCoverageMatchesTheUnionIntersectionAndDifferenceAtEveryCell()
    {
        var random = new Random(214);
        for (int iteration = 0; iteration < 40; iteration++)
        {
            var first = RandomRanges();
            var second = RandomRanges();
            var union = WorksheetSelection.Create(first);
            var mask = WorksheetSelection.Create(second);
            var intersection = union.Intersect(mask);
            var difference = union.Except(mask);
            long total = 0, shared = 0, left = 0;
            for (int row = 0; row < 12; row++)
            for (int column = 0; column < 12; column++)
            {
                var address = new CellAddress(row, column);
                bool a = first.Any(item => item.Contains(address));
                bool b = second.Any(item => item.Contains(address));
                Assert.Equal(a, union.Contains(address));
                Assert.Equal(a && b, intersection.Contains(address));
                Assert.Equal(a && !b, difference.Contains(address));
                if (a) total++;
                if (a && b) shared++;
                if (a && !b) left++;
            }
            Assert.Equal(total, union.CellCount);
            Assert.Equal(shared, intersection.CellCount);
            Assert.Equal(left, difference.CellCount);
            Assert.Equal(left, difference.DisjointAreas().Sum(area => area.Count));
        }

        CellRange[] RandomRanges() => Enumerable.Range(0, random.Next(1, 13)).Select(_ =>
            new CellRange(new(random.Next(12), random.Next(12)), new(random.Next(12), random.Next(12)))).ToArray();
    }

    [Fact]
    public void RemovingASecondAreaDoesNotFragmentNeighbouringRectangles()
    {
        var first = Range("A1", "B2");
        var second = Range("D1", "D2");
        var selection = WorksheetSelection.Create([first, second]);
        var trimmed = selection.Except(WorksheetSelection.Single(Range("D2", "D2")));
        Assert.Equal(new[] { first, Range("D1", "D1") }, trimmed.Areas);
        Assert.Equal(5, trimmed.CellCount);
    }

    [Fact]
    public async Task WholeRowsAndColumnsSummarizeSparseCellsAtWorkbookLimits()
    {
        var sheet = Worksheet.Create("Sparse") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(CellAddress.RowCount - 1, CellAddress.ColumnCount - 1), new("9"))
                .Add(new(0, CellAddress.ColumnCount - 1), new("2.5"))
                .Add(new(CellAddress.RowCount - 1, 0), new("-1.5"))
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var selection = ExcelSdk.LocateWorksheetSelection(session, sheet.Id, "XFD:XFD,1048576:1048576").Selection;
        Assert.Equal(CellAddress.RowCount + CellAddress.ColumnCount - 1, selection.CellCount);
        var summary = ExcelSdk.SummarizeWorksheetSelection(session, sheet.Id, selection);
        Assert.Equal(3, summary.Count);
        Assert.Equal(3, summary.NumberCount);
        Assert.Equal(10, summary.Sum!.Value, 10);
        Assert.Equal(-1.5, summary.Minimum);
        Assert.Equal(9, summary.Maximum);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task SummaryCountsOverlapsOnceAndIgnoresHiddenRowsColumnsAndNonnumericValues()
    {
        var sheet = Worksheet.Create("Metrics") with
        {
            Cells = Cells(("A1", new("10")), ("A2", new("=2+3")), ("A3", new("100")),
                ("A4", new("", Style: new(Bold: true))), ("B1", new("0012", CellValueKind.Text)),
                ("B2", new("TRUE")), ("B3", new("45")), ("B4", new("=\"\"")), ("C1", new("=1/0")), ("C2", new("99"))),
            ManuallyHiddenRows = [2], ManuallyHiddenColumns = [2]
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var areas = ExcelSdk.LocateWorksheetSelection(session, sheet.Id, "A1:B4, B1:C2, A1:B2").Selection;
        var shown = ExcelSdk.SummarizeWorksheetSelection(session, sheet.Id, areas);
        Assert.Equal(10, shown.CellCount);
        Assert.Equal(6, shown.IncludedCells);
        Assert.Equal(5, shown.Count);
        Assert.Equal(2, shown.NumberCount);
        Assert.Equal(0, shown.ErrorCount);
        Assert.Equal(15, shown.Sum);
        Assert.Equal(7.5, shown.Average);
        var unfiltered = ExcelSdk.SummarizeWorksheetSelection(session, sheet.Id, areas, includeHidden: true);
        Assert.Equal(10, unfiltered.IncludedCells);
        Assert.Equal(9, unfiltered.Count);
        Assert.Equal(5, unfiltered.NumberCount);
        Assert.Equal(1, unfiltered.ErrorCount);
        Assert.Equal(259, unfiltered.Sum!.Value, 10);
    }

    [Fact]
    public async Task VisibleLocationAndSummaryAgreeAfterApplyingAFilter()
    {
        var sheet = Worksheet.Create("Filtered") with
        {
            Cells = Cells(("A1", new("Status")), ("B1", new("Revenue")), ("A2", new("Ready")), ("B2", new("5")),
                ("A3", new("Pending")), ("B3", new("100")), ("A4", new("Ready")), ("B4", new("=B2*3"))),
            AutoFilter = new(Range("A1", "B4"), [new(0, new WorksheetValueFilter(["Ready"]))])
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var input = WorksheetSelection.Single(Range("B2", "B4"));
        var summarized = ExcelSdk.SummarizeWorksheetSelection(session, sheet.Id, input);
        var visible = ExcelSdk.SelectSpecialCells(session, sheet.Id, input, Address("B2"), WorksheetSelectionCriterion.VisibleCells);
        Assert.Equal(summarized.IncludedCells, visible.CellCount);
        Assert.Equal(2, summarized.Count);
        Assert.Equal(20, summarized.Sum!.Value, 10);
        Assert.False(visible.Contains(Address("B3")));
        Assert.Equal(120, ExcelSdk.SummarizeWorksheetSelection(session, sheet.Id, input, includeHidden: true).Sum!.Value, 10);
    }

    [Fact]
    public async Task NameBoxResolvesEscapedSheetNamesDefinedRangesAndSameSheetUnions()
    {
        var a = Worksheet.Create("Main");
        var b = Worksheet.Create("Q1, North's");
        var hidden = Worksheet.Create("Archive") with { Visibility = WorksheetVisibility.VeryHidden };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [a, b, hidden])
        {
            DefinedNames = [new(Guid.NewGuid(), "ReportBand", null, "='Q1, North''s'!$B$2:$D$4")]
        };
        await using var session = ExcelSdk.FromDocument(workbook);
        var name = ExcelSdk.LocateWorksheetSelection(session, a.Id, "ReportBand,F6");
        Assert.Equal(b.Id, name.SheetId);
        Assert.Equal(new[] { Range("B2", "D4"), Range("F6", "F6") }, name.Selection.Areas);
        var explicitSheet = ExcelSdk.LocateWorksheetSelection(session, a.Id, "'Q1, North''s'!$B:$D,7:8");
        Assert.Equal(b.Id, explicitSheet.SheetId);
        Assert.True(explicitSheet.Selection.Contains(Address("D1048576")));
        Assert.True(explicitSheet.Selection.Contains(Address("XFD8")));
        Assert.False(explicitSheet.Selection.Contains(Address("XFD9")));
        Assert.Throws<ArgumentException>(() => ExcelSdk.LocateWorksheetSelection(session, a.Id, "A1,'Q1, North''s'!A2"));
        Assert.Throws<ArgumentException>(() => ExcelSdk.LocateWorksheetSelection(session, a.Id, "Archive!A1"));
        Assert.Throws<ArgumentException>(() => ExcelSdk.LocateWorksheetSelection(session, a.Id, "XFE1,XFD1048577"));
    }

    [Fact]
    public async Task SpecialCellsKeepTheInputScopeAndSelectOnlyMatchingCells()
    {
        var sheet = Worksheet.Create("Current") with
        {
            Cells = Cells(("A1", new("2")), ("A2", new("3")), ("B1", new("=A1+A2")), ("C3", new("=1/0")), ("Z100", new("12"))),
            Validations = [new(Guid.NewGuid(), Range("A1", "B2"), WorksheetValidationKind.Whole, WorksheetValidationOperator.GreaterOrEqual, 0)],
            ManuallyHiddenRows = [1], ManuallyHiddenColumns = [1]
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var scope = WorksheetSelection.Create([Range("A1", "B2"), Range("C3", "C3")]);
        var anchor = Address("A1");
        Assert.Equal(2, Locate(WorksheetSelectionCriterion.Constants).CellCount);
        Assert.Equal(2, Locate(WorksheetSelectionCriterion.Formulas).CellCount);
        Assert.Equal(Range("C3", "C3"), Assert.Single(Locate(WorksheetSelectionCriterion.Errors).Areas));
        Assert.Equal(Range("B2", "B2"), Assert.Single(Locate(WorksheetSelectionCriterion.Blanks).Areas));
        Assert.Equal(2, Locate(WorksheetSelectionCriterion.VisibleCells).CellCount);
        Assert.Equal(4, Locate(WorksheetSelectionCriterion.DataValidation).CellCount);
        Assert.Equal(Range("Z100", "Z100"), Assert.Single(Locate(WorksheetSelectionCriterion.LastUsedCell).Areas));
        Assert.Equal(Range("A1", "B2"), Assert.Single(Locate(WorksheetSelectionCriterion.CurrentRegion).Areas));
        Assert.True(Locate(WorksheetSelectionCriterion.CurrentArray).IsEmpty);
        WorksheetSelection Locate(WorksheetSelectionCriterion criterion) =>
            ExcelSdk.SelectSpecialCells(session, sheet.Id, scope, anchor, criterion);
    }

    [Fact]
    public async Task DataNavigationStopsAtTheBlockBoundaryAndJumpsAcrossEmptyCells()
    {
        var sheet = Worksheet.Create("Navigation") with
        {
            Cells = Cells(("B1", new("2")), ("B2", new("3")), ("B4", new("=B2+1")), ("F4", new("10")))
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Assert.Equal(Address("B2"), Move("B1", WorksheetAxis.Row));
        Assert.Equal(Address("B4"), Move("B2", WorksheetAxis.Row));
        Assert.Equal(Address("F4"), Move("B4", WorksheetAxis.Column));
        Assert.Equal(Address("XFD4"), Move("F4", WorksheetAxis.Column));
        Assert.Equal(Address("F4"), Assert.Single(ExcelSdk.SelectSpecialCells(session, sheet.Id, WorksheetSelection.Empty, Address("B1"),
            WorksheetSelectionCriterion.LastUsedCell).Areas).Start);

        CellAddress Move(string from, WorksheetAxis axis) => ExcelSdk.NavigateWorksheetData(session, sheet.Id, Address(from), axis, forward: true);
    }

    private static CellRange Range(string start, string end) => new(Address(start), Address(end));

    private static CellAddress Address(string address) =>
        CellAddress.TryParse(address, out var parsed) ? parsed : throw new ArgumentException(address);

    private static ImmutableDictionary<CellAddress, Cell> Cells(params (string Address, Cell Cell)[] values) =>
        values.ToImmutableDictionary(item => Address(item.Address), item => item.Cell);
}
