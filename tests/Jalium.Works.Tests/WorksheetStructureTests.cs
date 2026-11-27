using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorksheetStructureTests
{
    [Fact]
    public void InsertingRowsMovesDataAndExpandsReferencesAcrossSheets()
    {
        var data = Sheet("Input Data", ("A1", "2"), ("A2", "4"), ("A3", "9"), ("C1", "=A2 + $A$3"))
            with { FrozenPane = new FrozenWorksheetPane(2, 1) };
        var report = Sheet("Report", ("A1", "=SUM('Input Data'!$A$1:$A$3)"),
            ("B1", "='Input Data'!A2"), ("C1", "=A2"), ("D1", "=SUM(Quarter)"));
        var name = new WorkbookDefinedName(Guid.NewGuid(), "Quarter", null, "='Input Data'!$A$1:$A$3");
        var original = new WorkbookDocument(Guid.NewGuid(), [data, report]) { DefinedNames = [name] };
        var session = DocumentSession.FromDocument(original);
        session.Execute(new InsertWorksheetAxis(data.Id, WorksheetAxis.Row, 1, 2));
        var result = Assert.IsType<WorkbookDocument>(session.Snapshot.Document);

        Assert.False(result.Sheets[0].Cells.ContainsKey(Address("A2")));
        Assert.Equal("4", ValueAt(result.Sheets[0], "A4"));
        Assert.Equal("9", ValueAt(result.Sheets[0], "A5"));
        Assert.Equal("=A4 + $A$5", ValueAt(result.Sheets[0], "C1"));
        Assert.Equal("=SUM('Input Data'!$A$1:$A$5)", ValueAt(result.Sheets[1], "A1"));
        Assert.Equal("='Input Data'!A4", ValueAt(result.Sheets[1], "B1"));
        Assert.Equal("=A2", ValueAt(result.Sheets[1], "C1"));
        Assert.Equal(new FrozenWorksheetPane(4, 1), result.Sheets[0].FrozenPane);
        Assert.Equal(name with { Formula = "='Input Data'!$A$1:$A$5" }, result.DefinedNames[0]);
        var calc = new WorkbookCalculation(result);
        Assert.Equal(15.0, calc.Value(report.Id, Address("A1")).Number);
        Assert.Equal(15.0, calc.Value(report.Id, Address("D1")).Number);
        Assert.True(session.Undo());
        Assert.Same(original, session.Snapshot.Document);
        Assert.True(session.Redo());
        Assert.Same(result, session.Snapshot.Document);
    }

    [Fact]
    public async Task DeletingColumnsRepairsRangesAndEmitsRefErrorsForRemovedTargets()
    {
        var data = Sheet("Input Data", ("A1", "2"), ("B1", "4"), ("C1", "9"), ("D1", "12"), ("E1", "=D1+$B$1"));
        var report = Sheet("Report", ("A1", "='Input Data'!B1"), ("A2", "=SUM('Input Data'!A1:D1)"),
            ("A3", "=SUM('Input Data'!$B:$D)"), ("A4", "=SUM('Input Data'!$1:$2)"),
            ("A5", "=\"'Input Data'!D1\""), ("A6", "=[Foreign.xlsx]'Input Data'!D1"),
            ("A7", "=SUM('Input Data':'Report'!D1)"));
        var original = new WorkbookDocument(Guid.NewGuid(), [data, report]);
        await using var sdk = WorksSdk.FromDocument(original);
        var request = new ApplyRequest(original.Id, 0, Guid.NewGuid(), "test",
            [new DeleteWorksheetAxis(data.Id, WorksheetAxis.Column, 1, 2)]);
        var result = sdk.ApplyCommands(request);
        Assert.Equal(result.Revision, sdk.ApplyCommands(request).Revision);
        var workbook = Assert.IsType<WorkbookDocument>(sdk.GetSnapshot().Document);

        Assert.Equal("12", ValueAt(workbook.Sheets[0], "B1"));
        Assert.Equal("=B1+#REF!", ValueAt(workbook.Sheets[0], "C1"));
        Assert.Equal("=#REF!", ValueAt(workbook.Sheets[1], "A1"));
        Assert.Equal("=SUM('Input Data'!A1:B1)", ValueAt(workbook.Sheets[1], "A2"));
        Assert.Equal("=SUM('Input Data'!$B:$B)", ValueAt(workbook.Sheets[1], "A3"));
        Assert.Equal("=SUM('Input Data'!$1:$2)", ValueAt(workbook.Sheets[1], "A4"));
        Assert.Equal("=\"'Input Data'!D1\"", ValueAt(workbook.Sheets[1], "A5"));
        Assert.Equal("=[Foreign.xlsx]'Input Data'!D1", ValueAt(workbook.Sheets[1], "A6"));
        Assert.Equal("=SUM('Input Data':'Report'!D1)", ValueAt(workbook.Sheets[1], "A7"));
        var calculated = new WorkbookCalculation(workbook);
        Assert.Equal("#REF!", calculated.Value(report.Id, Address("A1")).Text);
        Assert.Equal(14.0, calculated.Value(report.Id, Address("A2")).Number);
    }

    [Fact]
    public void InsertionsThatWouldLoseCellsAreAtomic()
    {
        var data = Sheet("Data", ("A1", "1"), ("XFD1048576", "boundary"));
        var original = new WorkbookDocument(Guid.NewGuid(), [data]);
        var session = DocumentSession.FromDocument(original);
        Assert.Throws<InvalidOperationException>(() => session.Execute(new InsertWorksheetAxis(data.Id, WorksheetAxis.Row, 0, 1)));
        Assert.Throws<InvalidOperationException>(() => session.Execute(new InsertWorksheetAxis(data.Id, WorksheetAxis.Column, 0, 1)));
        Assert.Same(original, session.Snapshot.Document);
        Assert.Equal(0, session.Snapshot.Revision);
    }

    private static Worksheet Sheet(string name, params (string Address, string Content)[] entries) => Worksheet.Create(name) with
    {
        Cells = entries.ToImmutableDictionary(entry => Address(entry.Address), entry => new Cell(entry.Content))
    };

    private static string ValueAt(Worksheet sheet, string address) => sheet.Cells[Address(address)].Input;

    private static CellAddress Address(string address)
        => CellAddress.TryParse(address, out var parsed) ? parsed : throw new InvalidDataException(address);
}
