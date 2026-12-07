using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorkbookDependencyTests
{
    [Fact]
    public void CrossSheetChangesRecalculateOnlyTheAffectedFormulaChain()
    {
        var data = Sheet("Source Data", ("A1", "5"), ("A1048576", "7"), ("B1", "3"));
        var report = Sheet("Report", ("A1", "=SUM('Source Data'!$A:$A)"), ("A2", "=A1*2"),
            ("B1", "='Source Data'!B1+1"), ("B2", "=B1^2"));
        var original = new WorkbookDocument(Guid.NewGuid(), [data, report]);
        var previous = new WorkbookCalculation(original);
        Assert.Equal([12d, 24d, 4d, 16d], Read(previous, report, "A1", "A2", "B1", "B2"));
        Assert.Equal(new WorkbookCalculationStatistics(4, 4, 0, 0, 3, 1), previous.DependencyStatistics);

        var changed = Update(original, "A1048575", "11");
        var calculation = previous.WithDocument(changed);
        Assert.Equal(new WorkbookCalculationStatistics(0, 2, 2, 2, 2, 0), calculation.DependencyStatistics);
        Assert.Equal([23d, 46d, 4d, 16d], Read(calculation, report, "A1", "A2", "B1", "B2"));
        Assert.Equal(2, calculation.DependencyStatistics.EvaluatedFormulas);
        Assert.Equal(Read(new WorkbookCalculation(changed), report, "A1", "A2", "B1", "B2"),
            Read(calculation, report, "A1", "A2", "B1", "B2"));
        Assert.Equal(24, previous.Value(report.Id, Address("A2")).Number);
        Assert.Equal(24, calculation.WithDocument(original).Value(report.Id, Address("A2")).Number);
    }

    [Fact]
    public void SheetSpansFollowMemberEditsAndTabOrder()
    {
        var first = Sheet("January 2026", ("B2", "10"), ("B3", "20"));
        var middle = Sheet("February 2026", ("B2", "30"));
        var last = Sheet("March", ("B2", "50"));
        var report = Sheet("Report", ("A1", "=SUM('January 2026:March'!B2:B3)"),
            ("A2", "=AVERAGE(Quarter)"), ("A3", "=SUM(Missing:March!B2)"),
            ("A4", "=MAX('March:January 2026'!B:B)"), ("A5", "=SUM('January 2026:March'!2:2)"));
        var quarter = new WorkbookDefinedName(Guid.NewGuid(), "Quarter", null, "='January 2026:March'!$B$2");
        var book = new WorkbookDocument(Guid.NewGuid(), [first, middle, last, report]) { DefinedNames = [quarter] };
        var calculation = new WorkbookCalculation(book);
        Assert.Equal([110d, 30d, 50d, 90d], Read(calculation, report, "A1", "A2", "A4", "A5"));
        Assert.Equal("#REF!", calculation.Value(report.Id, Address("A3")).Text);

        var changed = middle with { Cells = middle.Cells.SetItem(Address("B3"), new("40")) };
        calculation = calculation.WithDocument(book with { Sheets = [first, changed, last, report] });
        Assert.Equal(150d, calculation.Value(report.Id, Address("A1")).Number);
        Assert.Equal(30d, calculation.Value(report.Id, Address("A2")).Number);

        var reordered = calculation.WithDocument(book with { Sheets = [changed, first, last, report] });
        Assert.Equal([80d, 30d, 50d, 60d], Read(reordered, report, "A1", "A2", "A4", "A5"));
        Assert.Equal("=SUM(Q1:Q3!B3)", WorkbookReferences.Relocate("=SUM(Q1:Q3!B2)", 1, 0));
    }

    [Fact]
    public void DynamicRangesReplaceTheirPreviousDependenciesAfterRetargeting()
    {
        var data = Sheet("Data", ("A1", "Data!C1:C4"), ("B1", "0"), ("C1", "7"), ("D1", "11"));
        var report = Sheet("Report", ("A1", "=SUM(INDIRECT(Data!A1))"), ("A2", "=SUM(OFFSET(Data!C1,0,Data!B1,4,1))"));
        var book = new WorkbookDocument(Guid.NewGuid(), [data, report]);
        var calculation = new WorkbookCalculation(book);
        Assert.Equal([7d, 7d], Read(calculation, report, "A1", "A2"));
        Assert.Equal(2, calculation.DependencyStatistics.RangeDependencies);

        book = Update(Update(book, "A1", "Data!D1:D4"), "B1", "1");
        calculation = calculation.WithDocument(book);
        Assert.Equal([11d, 11d], Read(calculation, report, "A1", "A2"));
        book = Update(book, "C4", "13");
        calculation = calculation.WithDocument(book);
        Assert.Equal(2, calculation.DependencyStatistics.ReusedFormulas);
        Assert.Equal([11d, 11d], Read(calculation, report, "A1", "A2"));
        Assert.Equal(0, calculation.DependencyStatistics.EvaluatedFormulas);

        book = Update(book, "D4", "17");
        calculation = calculation.WithDocument(book);
        Assert.Equal([28d, 28d], Read(calculation, report, "A1", "A2"));
        Assert.Equal(2, calculation.DependencyStatistics.EvaluatedFormulas);
        Assert.Equal(Read(new WorkbookCalculation(book), report, "A1", "A2"), Read(calculation, report, "A1", "A2"));
    }

    [Fact]
    public void NamesTablesAndFilterCriteriaFollowTheirInputAndRebuildWhenDefinitionsChange()
    {
        var filter = new WorksheetFilter(new(Address("A1"), Address("B3")), [new(1, new WorksheetValueFilter(["Ready"]))]);
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", filter.Range, [new("Amount"), new("State")]);
        var data = Sheet("Data", ("A1", "Amount"), ("A2", "10"), ("A3", "20"), ("A4", "40"),
            ("B1", "State"), ("B2", "=Config!A1"), ("B3", "Ready")) with { Tables = [table], AutoFilter = filter };
        var config = Sheet("Config", ("A1", "Hold"));
        var report = Sheet("Report", ("A1", "=SUM(Sales)"), ("A2", "=SUM(Orders[Amount])"), ("A3", "=SUBTOTAL(9,Data!A2:A3)"));
        var definition = new WorkbookDefinedName(Guid.NewGuid(), "Sales", null, "=Data!$A:$A");
        var book = new WorkbookDocument(Guid.NewGuid(), [data, config, report]) { DefinedNames = [definition] };
        var time = new TestTimeProvider();
        var calculation = new WorkbookCalculation(book, time);
        Assert.Equal([70d, 30d, 20d], Read(calculation, report, "A1", "A2", "A3"));

        var filtered = book with { Sheets = book.Sheets.SetItem(1, config with { Cells = config.Cells.SetItem(default, new("Ready")) }) };
        calculation = calculation.WithDocument(filtered);
        Assert.Equal(2, calculation.DependencyStatistics.ReusedFormulas);
        Assert.Equal([70d, 30d, 30d], Read(calculation, report, "A1", "A2", "A3"));

        var expanded = table with { Range = new(Address("A1"), Address("B4")) };
        var redefined = filtered with
        {
            DefinedNames = [definition with { Formula = "=Data!$A$2" }],
            Sheets = filtered.Sheets.SetItem(0, data with { Tables = [expanded] })
        };
        calculation = calculation.WithDocument(redefined);
        Assert.Equal(3, calculation.DependencyStatistics.InvalidatedFormulas);
        Assert.Equal([10d, 70d, 30d], Read(calculation, report, "A1", "A2", "A3"));
        Assert.Equal(Read(new WorkbookCalculation(redefined, time), report, "A1", "A2", "A3"), Read(calculation, report, "A1", "A2", "A3"));
    }

    [Fact]
    public void VolatileAndCycleResultsStayCorrectAcrossSnapshots()
    {
        var sheet = Sheet("Data", ("A1", "=NOW()"), ("A2", "=HOUR(A1)"), ("B1", "=2*4"), ("C1", "=C2"), ("C2", "=C1"));
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var time = new TestTimeProvider();
        var previous = new WorkbookCalculation(book, time);
        Assert.Equal([12d, 8d], Read(previous, sheet, "A2", "B1"));
        Assert.Equal("#CYCLE!", previous.Value(sheet.Id, Address("C1")).Text);

        time.Now = time.Now.AddHours(3);
        book = Update(book, "C2", "34");
        var calculation = previous.WithDocument(book);
        Assert.Equal(1, calculation.DependencyStatistics.ReusedFormulas);
        Assert.Equal([15d, 8d, 34d], Read(calculation, sheet, "A2", "B1", "C1"));
        Assert.Equal([12d, 8d], Read(previous, sheet, "A2", "B1"));
        Assert.Equal("#CYCLE!", previous.Value(sheet.Id, Address("C1")).Text);
    }

    [Fact]
    public async Task ExcelSdkCalculatesEditedAndHistoricalRevisionsOfWholeAxisReferences()
    {
        var source = Sheet("Source", ("A1", "9"), ("B1", "4"));
        var report = Sheet("Report", ("A1", "=SUM(Source!$1:$1)"));
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, report]));
        var range = new CellRange(default, default);
        var initial = await session.CalculateAsync(report.Id, range);
        Assert.Equal(13, Assert.Single(initial.Cells).Value.Number);
        var update = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("C1"), new("5"));
        var committed = session.ApplyCommands(new ApplyRequest(session.DocumentId, initial.Revision, Guid.NewGuid(), "test", [new SetCells(source.Id, update)]));
        var current = await session.CalculateAsync(report.Id, range, committed.Revision);
        var history = await session.CalculateAsync(report.Id, range, initial.Revision);
        Assert.Equal(18, Assert.Single(current.Cells).Value.Number);
        Assert.Equal(13, Assert.Single(history.Cells).Value.Number);
        Assert.Equal("=SUM(Source!C:$B)+SUM(4:$2)", WorkbookReferences.Relocate("=SUM(Source!A:$B)+SUM(1:$2)", 3, 2));

        var removed = session.ApplyCommands(new ApplyRequest(session.DocumentId, committed.Revision, Guid.NewGuid(), "test", [new DeleteWorksheet(source.Id)]));
        var missing = await session.CalculateAsync(report.Id, range, removed.Revision);
        Assert.Equal("#REF!", Assert.Single(missing.Cells).Value.Text);
    }

    [Fact]
    public void CellEditHistoryKeepsCalculationCorrectAcrossBatchesUndoRedoAndBranching()
    {
        var source = Sheet("Data", ("A1", "7"), ("A1048576", "9"));
        var report = Sheet("Report", ("A1", "=Data!A1+Data!A1048576"), ("B1", "=90"));
        var book = new WorkbookDocument(Guid.NewGuid(), [source, report]);
        var session = DocumentSession.FromDocument(book);
        var calculation = new WorkbookCalculation(book);
        Assert.Equal([16d, 90d], Read(calculation, report, "A1", "B1"));

        session.Execute(new EditBatch([Edit("A1", new("3")), Edit("A1", new("7")), Edit("A1048576", null)]));
        var committed = (WorkbookDocument)session.Snapshot.Document;
        calculation = calculation.WithDocument(committed);
        Assert.Equal(1, calculation.DependencyStatistics.ReusedFormulas);
        Assert.Equal([7d, 90d], Read(calculation, report, "A1", "B1"));
        Assert.True(session.Undo());
        calculation = calculation.WithDocument((WorkbookDocument)session.Snapshot.Document);
        Assert.Equal([16d, 90d], Read(calculation, report, "A1", "B1"));
        Assert.True(session.Redo());
        calculation = calculation.WithDocument((WorkbookDocument)session.Snapshot.Document);
        Assert.Equal([7d, 90d], Read(calculation, report, "A1", "B1"));
        Assert.True(session.Undo());
        session.Execute(Edit("A1", new("11")));
        var branch = (WorkbookDocument)session.Snapshot.Document;
        calculation = calculation.WithDocument(branch);
        Assert.Equal([20d, 90d], Read(calculation, report, "A1", "B1"));
        Assert.Equal(Read(new WorkbookCalculation(branch), report, "A1", "B1"), Read(calculation, report, "A1", "B1"));

        SetCells Edit(string address, Cell? value) => new(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address(address), value));
    }

    private static Worksheet Sheet(string name, params (string Address, string Input)[] entries) => Worksheet.Create(name) with
    {
        Cells = entries.ToImmutableDictionary(entry => Address(entry.Address), entry => new Cell(entry.Input))
    };

    private static WorkbookDocument Update(WorkbookDocument book, string address, string input) => book with
    {
        Sheets = book.Sheets.SetItem(0, book.Sheets[0] with { Cells = book.Sheets[0].Cells.SetItem(Address(address), new Cell(input)) })
    };

    private static double[] Read(WorkbookCalculation calculation, Worksheet sheet, params string[] addresses)
        => addresses.Select(address =>
        {
            var value = calculation.Value(sheet.Id, Address(address));
            Assert.Equal(FormulaValueKind.Number, value.Kind);
            return value.Number;
        }).ToArray();

    private static CellAddress Address(string label) => CellAddress.TryParse(label, out var address) ? address : throw new ArgumentException(label);

    private sealed class TestTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
