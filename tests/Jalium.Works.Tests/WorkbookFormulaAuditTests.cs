using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorkbookFormulaAuditTests
{
    [Fact]
    public void WholeColumnAndCrossSheetLinksRetainShortestDepthInBothDirections()
    {
        var data = Sheet("Raw Data", ("A1", "7"), ("A1048576", "3"), ("B1", "=A1*2"));
        var report = Sheet("Report", ("C1", "=SUM('Raw Data'!A:A)+'Raw Data'!B1"), ("D1", "=C1+1"));
        var workbook = new WorkbookDocument(Guid.NewGuid(), [data, report]);
        var calculation = new WorkbookCalculation(workbook);
        var existing = calculation.DependencyStatistics;

        var audit = calculation.Audit(CellAt(report, "D1"));
        Assert.Equal(25, audit.Value.Number);
        Assert.Contains(new WorksheetFormulaDependency(report.Id, Range("C1"), 1), audit.Precedents);
        Assert.Contains(new WorksheetFormulaDependency(data.Id, Range("A1", "A1048576"), 2), audit.Precedents);
        Assert.Contains(new WorksheetFormulaDependency(data.Id, Range("B1"), 2), audit.Precedents);
        Assert.Contains(new WorksheetFormulaDependency(data.Id, Range("A1"), 3), audit.Precedents);
        Assert.Empty(audit.Dependents);
        Assert.Equal(existing, calculation.DependencyStatistics);

        var reverse = calculation.Audit(CellAt(data, "A1048576"));
        Assert.Equal([
            new WorksheetFormulaDependency(report.Id, Range("C1"), 1),
            new WorksheetFormulaDependency(report.Id, Range("D1"), 2)
        ], reverse.Dependents.ToArray());
        Assert.False(reverse.ReferenceSearchLimited);
    }

    [Fact]
    public void StaticLinksShowUnselectedBranchButItsStepsAreNotExecuted()
    {
        var sheet = Sheet("Sheet1", ("A1", "9"), ("B1", "=1/0"), ("C1", "=IF(FALSE,B1,A1)+(2*3)"));
        var calculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var audit = calculation.Audit(CellAt(sheet, "C1"));
        Assert.Equal(15, audit.Value.Number);
        Assert.Contains(new WorksheetFormulaDependency(sheet.Id, Range("B1"), 1), audit.Precedents);
        Assert.Contains(new WorksheetFormulaDependency(sheet.Id, Range("A1"), 1), audit.Precedents);
        Assert.DoesNotContain(audit.Steps, step => step.Cell.Address == Address("B1") || step.Expression == "B1");
        Assert.Contains(audit.Steps, step => step.Expression == "(2*3)" && step.Value.Number == 6);
        Assert.Equal("IF(FALSE,B1,A1)+(2*3)", audit.Steps[^1].Expression);
        Assert.Equal(0, audit.Steps[^1].Level);
        Assert.Empty(audit.ErrorSources);
    }

    [Fact]
    public void DynamicReverseLinksUseThePinnedSnapshotAndRetargetWithTheWorkbook()
    {
        var data = Sheet("Data", ("A1", "Data!C1:C4"), ("B1", "0"), ("C1", "7"), ("D1", "11"));
        var report = Sheet("Report", ("A1", "=SUM(INDIRECT(Data!A1))"), ("A2", "=SUM(OFFSET(Data!C1,0,Data!B1,4,1))"));
        var workbook = new WorkbookDocument(Guid.NewGuid(), [data, report]);
        var calculation = new WorkbookCalculation(workbook);
        var resolved = calculation.Audit(CellAt(report, "A1"));
        Assert.Equal(7, resolved.Value.Number);
        Assert.Contains(new WorksheetFormulaDependency(data.Id, Range("C1", "C4"), 1), resolved.Precedents);
        Assert.Equal(2, calculation.Audit(CellAt(data, "C4")).Dependents.Length);
        Assert.Empty(calculation.Audit(CellAt(data, "D4")).Dependents);

        var changedData = data with { Cells = data.Cells.SetItem(Address("A1"), new("Data!D1:D4")).SetItem(Address("B1"), new("1")) };
        var changed = calculation.WithDocument(workbook with { Sheets = [changedData, report] });
        Assert.Empty(changed.Audit(CellAt(data, "C4")).Dependents);
        Assert.Equal(2, changed.Audit(CellAt(data, "D4")).Dependents.Length);
        Assert.Equal(2, calculation.Audit(CellAt(data, "C4")).Dependents.Length);
    }

    [Fact]
    public void ReportsOriginalErrorsAndCyclePathAndDoesNotAttributeHandledErrorsToFallback()
    {
        var first = Sheet("Data", ("A1", "=1/0"), ("B1", "=A1+4"), ("C1", "=B1"),
            ("A2", "=IFERROR(A1,1/0)"), ("B2", "=IFERROR(A1,A1)"), ("L1", "=L2"), ("L2", "=Other!A1"));
        var other = Sheet("Other", ("A1", "=Data!L1"));
        var calculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [first, other]));
        var origin = new WorksheetFormulaError(CellAt(first, "A1"), "#DIV/0!");
        Assert.Equal(origin, Assert.Single(calculation.Audit(CellAt(first, "C1")).ErrorSources));
        Assert.Equal(new WorksheetFormulaError(CellAt(first, "A2"), "#DIV/0!"),
            Assert.Single(calculation.Audit(CellAt(first, "A2")).ErrorSources));
        Assert.Equal(origin, Assert.Single(calculation.Audit(CellAt(first, "B2")).ErrorSources));

        var cycle = calculation.Audit(CellAt(first, "L1"));
        Assert.Equal("#CYCLE!", cycle.Value.Text);
        Assert.Equal([CellAt(first, "L1"), CellAt(first, "L2"), CellAt(other, "A1"), CellAt(first, "L1")], cycle.Cycle.ToArray());
    }

    [Fact]
    public void ProtectedFormulaDoesNotLeakSourceThroughDirectOrNestedSteps()
    {
        var original = Sheet("Protected", ("A1", "=99/A6"), ("A6", "=0/0"), ("B1", "=A1*2"));
        var sheet = original with
        {
            Protection = new(),
            Cells = original.Cells.SetItem(Address("A1"), original.Cells[Address("A1")] with { Style = new() { HiddenFormula = true } })
        };
        var calculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var hidden = calculation.Audit(CellAt(sheet, "A1"));
        Assert.True(hidden.FormulaHidden);
        Assert.Null(hidden.Formula);
        Assert.Empty(hidden.Precedents);
        Assert.Empty(hidden.Steps);
        Assert.Empty(hidden.ErrorSources);
        Assert.Equal(new WorksheetFormulaDependency(sheet.Id, Range("B1"), 1), Assert.Single(hidden.Dependents));

        var visible = calculation.Audit(CellAt(sheet, "B1"));
        Assert.Equal("#DIV/0!", visible.Value.Text);
        Assert.DoesNotContain(visible.Steps, step => step.Cell.Address == Address("A1") || step.Expression.Contains("99/A6", StringComparison.Ordinal));
        Assert.DoesNotContain(visible.Precedents, link => link.Range.Contains(Address("A6")));
        Assert.Equal(new WorksheetFormulaError(CellAt(sheet, "A1"), "#DIV/0!"), Assert.Single(visible.ErrorSources));
    }

    [Fact]
    public void AuditDoesNotResampleClockAndSupportsCancellation()
    {
        var sheet = Sheet("Clock", ("A1", "=NOW()"));
        var clock = new RecordedClock();
        var calculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]), clock);
        var expected = calculation.Value(sheet.Id, Address("A1"));
        var statistics = calculation.DependencyStatistics;
        clock.Now = clock.Now.AddHours(9);
        var audited = calculation.Audit(CellAt(sheet, "A1"));
        Assert.Equal(expected, audited.Value);
        Assert.Equal(1, clock.Calls);
        Assert.Equal(statistics, calculation.DependencyStatistics);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => calculation.Audit(CellAt(sheet, "A1"), cancellation.Token));
    }

    [Fact]
    public async Task ExcelSdkAuditsTheRequestedRevisionWithoutCommittingAnything()
    {
        var sheet = Sheet("Report", ("A1", "2"), ("B1", "=A1*3"));
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var first = session.GetSnapshot();
        var result = session.ApplyCommands(new ApplyRequest(first.Document.Id, first.Revision, Guid.NewGuid(), "unit-test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("A1"), new("5")))]));
        var original = await ExcelSdk.AuditFormulaAsync(session, sheet.Id, Address("B1"), first.Revision);
        var current = await ExcelSdk.AuditFormulaAsync(session, sheet.Id, Address("B1"));
        Assert.Equal(6, original.Value.Number);
        Assert.Equal(15, current.Value.Number);
        Assert.Equal(result.Revision, session.GetSnapshot().Revision);
    }

    private static Worksheet Sheet(string name, params (string Address, string Text)[] cells)
        => Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(cell => Address(cell.Address), cell => new Cell(cell.Text)) };

    private static WorksheetFormulaCell CellAt(Worksheet sheet, string address) => new(sheet.Id, Address(address));

    private static CellRange Range(string start, string? end = null) => new(Address(start), Address(end ?? start));

    private static CellAddress Address(string value)
        => CellAddress.TryParse(value, out var result) ? result : throw new ArgumentException("Invalid test address.", nameof(value));

    private sealed class RecordedClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 11, 27, 7, 0, 0, TimeSpan.Zero);
        internal int Calls { get; private set; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow()
        {
            Calls++;
            return Now;
        }
    }
}
