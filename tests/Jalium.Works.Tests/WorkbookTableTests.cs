using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using FileFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookTableTests
{
    [Fact]
    public async Task ExpandsRowsRenamesReferencesAndConvertsWithTheResultsIntact()
    {
        var sheet = Worksheet.Create("订单");
        var summary = Worksheet.Create("报告");
        var columns = ImmutableArray.Create(new WorkbookTableColumn("数量"), new WorkbookTableColumn("单价"),
            new WorkbookTableColumn("金额", "=[@数量]*[@单价]"));
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", Range("A1", "C3"), columns);
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet, summary]));
        Apply(new SetCells(sheet.Id, Cells(("A2", "2"), ("B2", "5"), ("A3", "3"), ("B3", "7"))),
            new SetWorkbookTable(sheet.Id, table),
            new SetCells(summary.Id, Cells(("A1", "=SUM(Orders[金额])"), ("A2", "=\"Orders[金额]\""),
                ("A3", "=SUM(Orders[[数量]:[单价]])"), ("A4", "=Orders[[#Headers],[金额]]"), ("A5", "=SUM(Orders)"))));
        Assert.Equal(31, Value(summary.Id, "A1").Number);
        Assert.Equal(17, Value(summary.Id, "A3").Number);
        Assert.Equal("金额", Value(summary.Id, "A4").Text);
        Assert.Equal(48, Value(summary.Id, "A5").Number);

        Apply(new SetCells(sheet.Id, Cells(("A4", "4"), ("B4", "8"))));
        Assert.Equal("A1:C4", Assert.Single(Book().Sheets[0].Tables).Range.ToString());
        Assert.Equal(32, Value(sheet.Id, "C4").Number);
        Assert.Equal(63, Value(summary.Id, "A1").Number);

        Apply(new SetCells(sheet.Id, Cells(("A1", "件数"))));
        var renamed = Assert.Single(Book().Sheets[0].Tables);
        Assert.Equal("件数", renamed.Columns[0].Title);
        Assert.Equal("=[@[件数]]*[@单价]", renamed.Columns[2].CalculatedFormula);
        Apply(new SetWorkbookTable(sheet.Id, renamed with { Name = "FulfilledOrders" }));
        var calculationSheet = Book().Sheets[1];
        Assert.Equal("=SUM(FulfilledOrders[金额])", calculationSheet.Cells[Address("A1")].Input);
        Assert.Equal("=\"Orders[金额]\"", calculationSheet.Cells[Address("A2")].Input);
        Assert.Equal(63, Value(summary.Id, "A1").Number);
        Assert.Equal(32, Value(sheet.Id, "C4").Number);

        Apply(new ConvertWorkbookTableToRange(sheet.Id, table.Id));
        Assert.Empty(Book().Sheets[0].Tables);
        Assert.Equal("=SUM('订单'!$C$2:$C$4)", Book().Sheets[1].Cells[Address("A1")].Input);
        Assert.Equal("='订单'!$A$4*'订单'!$B$4", Book().Sheets[0].Cells[Address("C4")].Input);
        Assert.Equal(63, Value(summary.Id, "A1").Number);
        Assert.Equal("#315D85", Book().Sheets[0].Cells[Address("A1")].Style?.Fill);
        Assert.True(session.Undo());
        Assert.Equal(table.Id, Assert.Single(Book().Sheets[0].Tables).Id);

        WorkbookDocument Book() => ExcelSdk.GetDocument(session);
        FormulaValue Value(Guid owner, string cell) => new WorkbookCalculation(Book()).Value(owner, Address(cell));
        void Apply(params DocumentEdit[] edits) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
            Guid.NewGuid(), "tester", [.. edits]));
    }

    [Fact]
    public async Task WritesNativeTablePartsAndPreservesTotalsCalculatedColumnsAndStyle()
    {
        var sheet = Worksheet.Create("项目");
        var table = new WorkbookTable(Guid.NewGuid(), "Delivery", Range("B2", "D5"),
            [new("条目", TotalsLabel: "合计"), new("数值"), new("数值[税]", "=[@数值]*2",
                WorkbookTableTotalsFunction.Sum)], HasTotalsRow: true,
            Style: new WorkbookTableStyle("TableStyleMedium4", HighlightFirst: true));
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test",
            [new SetCells(sheet.Id, Cells(("B3", "甲"), ("C3", "8"), ("B4", "乙"), ("C4", "13"))),
                new SetWorkbookTable(sheet.Id, table)]));
        foreach (var format in new[] { FileFormat.Xlsx, FileFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == FileFormat.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(stream.ToArray()), false);
                var part = Assert.Single(Assert.Single(native.WorkbookPart!.WorksheetParts).TableDefinitionParts);
                var nativeTable = Assert.IsType<DocumentFormat.OpenXml.Spreadsheet.Table>(part.Table);
                Assert.Equal("Delivery", nativeTable.DisplayName?.Value);
                Assert.Equal("B2:D5", nativeTable.Reference?.Value);
                Assert.Equal("B2:D4", nativeTable.AutoFilter?.Reference?.Value);
                Assert.Equal("TableStyleMedium4", nativeTable.TableStyleInfo?.Name?.Value);
                Assert.Equal(3, nativeTable.TableColumns!.ChildElements.Count);
                Assert.Empty(new OpenXmlValidator().Validate(part));
            }
            stream.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Delivery" + DocumentStore.Extension(format)));
            var book = ExcelSdk.GetDocument(reopened);
            var loaded = Assert.Single(book.Sheets[0].Tables);
            Assert.Equal(table.Id, loaded.Id);
            var columns = format == FileFormat.Xlsx ? table.Columns.SetItem(2, table.Columns[2] with
            {
                CalculatedFormula = "=[[#This Row],[数值]]*2"
            }) : table.Columns;
            Assert.Equal(columns.ToArray(), loaded.Columns.ToArray());
            Assert.Equal(table.Style, loaded.Style);
            Assert.True(loaded.HasTotalsRow);
            var calculation = new WorkbookCalculation(book);
            Assert.Equal(42, calculation.Value(sheet.Id, Address("D5")).Number);
            Assert.Equal("#2E684F", calculation.DisplayStyle(sheet.Id, Address("B2"))?.Fill);
        }
    }

    [Fact]
    public void InsertingDataRowsFillsCalculatedColumnsAndProtectsHeaderOperations()
    {
        var sheet = Worksheet.Create("费用");
        var owner = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        owner.Execute(new SetCells(sheet.Id, Cells(("A2", "3"), ("A3", "4"))));
        var table = new WorkbookTable(Guid.NewGuid(), "Expenses", Range("A1", "B3"),
            [new("成本"), new("补贴", "=A2*$E$1")]);
        owner.Execute(new SetCells(sheet.Id, Cells(("E1", "2"))));
        owner.Execute(new SetWorkbookTable(sheet.Id, table));
        owner.Execute(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 2));
        var workbook = Assert.IsType<WorkbookDocument>(owner.Snapshot.Document);
        var grown = Assert.Single(workbook.Sheets[0].Tables);
        Assert.Equal("A1:B5", grown.Range.ToString());
        Assert.Equal("=A2*$E$1", grown.Columns[1].CalculatedFormula);
        Assert.Equal("=A3*$E$1", workbook.Sheets[0].Cells[Address("B3")].Input);
        Assert.Equal(6, new WorkbookCalculation(workbook).Value(sheet.Id, Address("B4")).Number);
        var before = owner.Snapshot;
        Assert.Throws<InvalidOperationException>(() => owner.Execute(new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1)));
        Assert.Same(before, owner.Snapshot);
        Assert.Throws<WorksheetMergeException>(() => owner.Execute(new SetWorksheetMerge(sheet.Id, new(Guid.NewGuid(), Range("A2", "A3")))));
        Assert.Same(before, owner.Snapshot);
    }

    private static ImmutableDictionary<CellAddress, Cell?> Cells(params (string Address, string Text)[] values)
        => values.ToImmutableDictionary(value => Address(value.Address), value => (Cell?)new Cell(value.Text));

    private static CellAddress Address(string text)
        => CellAddress.TryParse(text, out var address) ? address : throw new InvalidOperationException(text);

    private static CellRange Range(string start, string end) => new(Address(start), Address(end));
}
