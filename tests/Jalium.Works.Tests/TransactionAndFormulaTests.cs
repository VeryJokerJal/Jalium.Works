using System.Collections.Immutable;
using Jalium.Works.Engine;
using static Jalium.Works.Tests.OfficeRoundTripTests;

namespace Jalium.Works.Tests;

public sealed class TransactionAndFormulaTests
{
    [Fact]
    public void BatchRollsBackWhenAnyTargetIsInvalid()
    {
        var session = DocumentSession.Create(DocumentKind.Workbook);
        var before = session.Snapshot;
        var sheet = ((WorkbookDocument)before.Document).Sheets[0];
        var values = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("C4"), new Cell("9"));
        Assert.Throws<EditConflictException>(() => session.Execute(new EditBatch([new SetCells(sheet.Id, values), new SetCells(Guid.NewGuid(), values)])));
        Assert.Same(before, session.Snapshot);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public void StaleCommandCannotWriteAndDuplicateDeliveryIsIdempotent()
    {
        var session = DocumentSession.Create(DocumentKind.Text);
        var before = session.Snapshot;
        var command = EditCommand.Create(before, new ReplaceParagraphs([TextParagraph.Create("one")]));
        var result = session.Execute(command);
        Assert.Equal(result, session.Execute(command));
        Assert.Throws<EditConflictException>(() => session.Execute(EditCommand.Create(before, new ReplaceParagraphs([TextParagraph.Create("stale")]))));
        Assert.True(session.Undo());
        Assert.True(session.Redo());
        Assert.Equal("one", ((TextDocument)session.Snapshot.Document).Paragraphs[0].Text);
    }

    [Fact]
    public void FormulaSeparatesErrorsReferenceValuesAndLazyBranches()
    {
        var sheet = Worksheet.Create("Sheet1");
        sheet = sheet with
        {
            Cells = sheet.Cells.Add(Address("A1"), new Cell("=A2")).Add(Address("A2"), new Cell("=A1"))
                .Add(Address("B1"), new Cell("=IF(FALSE,1/0,42)")).Add(Address("B2"), new Cell("=B1/0"))
                .Add(Address("C1"), new Cell("2", CellValueKind.Text)).Add(Address("C2"), new Cell("=SUM(C1,TRUE,7)"))
                .Add(Address("D1"), new Cell("=ROUND(2.55,1)")).Add(Address("D2"), new Cell("=AVERAGE(C1)"))
        };
        var calculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Assert.Equal("#CYCLE!", calculation.Value(sheet.Id, Address("A1")).Text);
        Assert.Equal(42, calculation.Value(sheet.Id, Address("B1")).Number);
        Assert.Equal("#DIV/0!", calculation.Value(sheet.Id, Address("B2")).Text);
        Assert.Equal(8, calculation.Value(sheet.Id, Address("C2")).Number);
        Assert.Equal(2.6, calculation.Value(sheet.Id, Address("D1")).Number, 8);
        Assert.Equal("#DIV/0!", calculation.Value(sheet.Id, Address("D2")).Text);
    }

    [Theory]
    [InlineData("=$A1+B$2+$C$3", 2, 1, "=$A3+C$2+$C$3")]
    [InlineData("=SUM(A1:A4)", -1, 0, "=SUM(#REF!)")]
    [InlineData("=LOG10(A1)+1E10&\"A1:Z9\"", 2, 3, "=LOG10(D3)+1E10&\"A1:Z9\"")]
    [InlineData("='A1'!A1:B5", 2, 3, "='A1'!D3:E7")]
    public void FormulaCopyRewritesOnlyRelativeReferenceCoordinates(string code, int rows, int columns, string expected)
        => Assert.Equal(expected, WorkbookReferences.Relocate(code, rows, columns));

    [Fact]
    public void SheetRenameRemovalAndFillAreAtomicAndUpdateReferences()
    {
        var session = DocumentSession.Create(DocumentKind.Workbook);
        var source = ((WorkbookDocument)session.Snapshot.Document).Sheets[0];
        var read = Worksheet.Create("Report");
        session.Execute(new EditBatch(
        [
            new AddWorksheet(read),
            new SetCells(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("A1"), new Cell("4")).Add(Address("A2"), new Cell("6"))),
            new SetCells(read.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("B1"), new Cell("=Sheet1!A1*2")))
        ]));
        session.Execute(new RenameWorksheet(source.Id, "Sales' notes"));
        session.Execute(new FillRange(read.Id, new CellRange(Address("B1"), Address("B2")), FillDirection.Down));
        var workbook = (WorkbookDocument)session.Snapshot.Document;
        Assert.Equal("='Sales'' notes'!A2*2", workbook.Sheets[1].Cells[Address("B2")].Input);
        Assert.Equal(12, new WorkbookCalculation(workbook).Value(read.Id, Address("B2")).Number);
        session.Execute(new DeleteWorksheet(source.Id));
        var sheetDeleted = (WorkbookDocument)session.Snapshot.Document;
        Assert.Equal("=#REF!*2", sheetDeleted.Sheets[0].Cells[Address("B2")].Input);
        Assert.Equal("#REF!", new WorkbookCalculation(sheetDeleted).Value(read.Id, Address("B2")).Text);
        Assert.True(session.Undo());
        Assert.Same(workbook, session.Snapshot.Document);
    }

    [Fact]
    public void SortKeepsCompleteRecordsStableAndRelocatesFormulasWithUndo()
    {
        var format = new CellStyle(Bold: true, Fill: "#A7CAAD");
        var sheet = Worksheet.Create("Orders");
        sheet = sheet with
        {
            Cells = sheet.Cells
                .Add(Address("A1"), new Cell("Score"))
                .Add(Address("A2"), new Cell("4")).Add(Address("B2"), new Cell("west")).Add(Address("C2"), new Cell("w1"))
                .Add(Address("A3"), new Cell("100")).Add(Address("B3"), new Cell("east")).Add(Address("C3"), new Cell("e1", Style: format))
                .Add(Address("A4"), new Cell("100")).Add(Address("B4"), new Cell("east")).Add(Address("C4"), new Cell("e2"))
                .Add(Address("A5"), new Cell("11")).Add(Address("B5"), new Cell("north")).Add(Address("C5"), new Cell("n1"))
                .Add(Address("B6"), new Cell("east")).Add(Address("C6"), new Cell("e3"))
                .Add(Address("D3"), new Cell("=$E$1+A3*2", ImportedCache: "200")).Add(Address("E1"), new Cell("70"))
        };
        var original = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var session = DocumentSession.FromDocument(original);
        session.Execute(new SortRows(sheet.Id, new CellRange(Address("A1"), Address("D6")), [new(1), new(0, SortDirection.Descending)], true));
        var ordered = (WorkbookDocument)session.Snapshot.Document;
        var cells = ordered.Sheets[0].Cells;
        Assert.Equal("Score", cells[Address("A1")].Input);
        Assert.Equal(new[] { "e1", "e2", "e3", "n1", "w1" }, Enumerable.Range(2, 5).Select(row => cells[Address($"C{row}")].Input));
        Assert.Equal(format, cells[Address("C2")].Style);
        Assert.Equal("=$E$1+A2*2", cells[Address("D2")].Input);
        Assert.Null(cells.GetValueOrDefault(Address("D3")));
        Assert.Equal(270, new WorkbookCalculation(ordered).Value(sheet.Id, Address("D2")).Number);
        Assert.Equal("70", cells[Address("E1")].Input);
        Assert.True(session.Undo());
        Assert.Same(original, session.Snapshot.Document);
    }

    [Fact]
    public void SortUsesDeterministicTypesAndLeavesEmptyKeysAtTheEnd()
    {
        var sheet = Worksheet.Create("Mixed");
        sheet = sheet with
        {
            Cells = sheet.Cells.Add(Address("A1"), new Cell("2", CellValueKind.Text))
                .Add(Address("A2"), new Cell("100")).Add(Address("A3"), new Cell("TRUE"))
                .Add(Address("A4"), new Cell("#N/A", CellValueKind.Error))
                .Add(Address("B5"), new Cell("blank record")).Add(Address("A6"), new Cell("1"))
        };
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var range = new CellRange(Address("A1"), Address("B6"));
        session.Execute(new SortRows(sheet.Id, range, [new(0)]));
        var arranged = ((WorkbookDocument)session.Snapshot.Document).Sheets[0].Cells;
        Assert.Equal(new[] { "1", "100", "2", "TRUE", "#N/A" }, Enumerable.Range(1, 5).Select(row => arranged[Address($"A{row}")].Input));
        Assert.Equal("blank record", arranged[Address("B6")].Input);
        Assert.False(session.Execute(new SortRows(sheet.Id, range, [new(0)])).Changed);
        Assert.Throws<ArgumentException>(() => session.Execute(new SortRows(sheet.Id, range, [new(2)])));
    }
}
