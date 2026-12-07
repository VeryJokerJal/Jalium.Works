using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using static Jalium.Works.Tests.OfficeRoundTripTests;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetDataTableTests
{
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Fact]
    public async Task OneAndTwoVariableTablesMatchExcelAndKeepTheirLiveInputs()
    {
        var (book, sheet) = Model();
        await using var work = ExcelSdk.FromDocument(book);
        AddTables(work, sheet);
        var calculation = new WorkbookCalculation(ExcelSdk.GetDocument(work));
        Assert.Equal(12, calculation.Value(sheet, Address("E4")).Number);
        Assert.Equal(9, calculation.Value(sheet, Address("F6")).Number);
        Assert.Equal(12, calculation.Value(sheet, Address("J4")).Number);
        Assert.Equal(7, calculation.Value(sheet, Address("J5")).Number);
        Assert.Equal(40, calculation.Value(sheet, Address("E10")).Number);
        Assert.Equal(80, calculation.Value(sheet, Address("E11")).Number);
        Assert.Equal(121, calculation.Value(sheet, Address("A6")).Number);
        Assert.Equal(2, calculation.Value(sheet, Address("A2")).Number);
        Assert.Equal(3, calculation.Value(sheet, Address("B2")).Number);
        Assert.Equal(14, calculation.CalculatedDestinations(sheet).Length);

        var view = await work.CalculateAsync(sheet, Area("E4", "F4"));
        Assert.Equal(WorkbookFormulaResultOrigin.Calculated, view.Cells[0].ResultOrigin);
        Assert.Null(view.Cells[0].Input);
        var denied = Assert.Throws<WorksSdkException>(() => Write(work, sheet, "E4", new("100")));
        Assert.Equal("DATA_TABLE_EDIT_CONFLICT", denied.Diagnostic.Code);
        Write(work, sheet, "E4", new("", Style: new(Bold: true)));
        Assert.Equal(12, Read(work, sheet, "E4").Value.Number);
    }

    [Theory]
    [InlineData(WorkbookCalculationMode.Manual, 6)]
    [InlineData(WorkbookCalculationMode.AutomaticExceptDataTables, 14)]
    public async Task FrozenTablesKeepResultsAcrossEditsAndReopenUntilExplicitRecalculation(WorkbookCalculationMode mode, int formula)
    {
        var (book, sheet) = Model();
        await using var work = ExcelSdk.FromDocument(book);
        AddTables(work, sheet);
        await ExcelSdk.SetCalculationModeAsync(work, mode);
        Write(work, sheet, "B2", new("7"));
        Assert.Equal(formula, Read(work, sheet, "C2").Value.Number);
        Assert.Equal(12, Read(work, sheet, "E4").Value.Number);
        Assert.True(Read(work, sheet, "E4").NeedsRecalculation);
        foreach (var format in new[] { Format.Works, Format.Xlsx })
        {
            await using var reopened = await Open(await Save(work, format), format);
            Assert.Equal(mode, ExcelSdk.GetDocument(reopened).CalculationMode);
            Assert.Equal(12, Read(reopened, sheet, "E4").Value.Number);
            Assert.True(Read(reopened, sheet, "E4").NeedsRecalculation);
            await ExcelSdk.RecalculateAsync(reopened, sheet);
            Assert.Equal(28, Read(reopened, sheet, "E4").Value.Number);
            Assert.False(Read(reopened, sheet, "E4").NeedsRecalculation);
            Assert.Equal(2, Read(reopened, sheet, "A2").Value.Number);
            Assert.Equal(7, Read(reopened, sheet, "B2").Value.Number);
            if (format == Format.Xlsx)
            {
                var updates = await Save(reopened, format);
                Assert.Equal("28", ReadCell(Part(updates, "xl/worksheets/sheet1.xml"), "E4").Element(Spreadsheet + "v")?.Value);
                await using var fresh = await Open(updates, format);
                Assert.False(Read(fresh, sheet, "E4").NeedsRecalculation);
            }
        }
    }

    [Fact]
    public async Task NativeEditsPublishDataTableResultsWithoutReplacingOtherWorksheetParts()
    {
        var (book, sheet) = Model();
        await using var seed = ExcelSdk.FromDocument(book);
        AddTables(seed, sheet);
        byte[] source = await Save(seed, Format.Xlsx);
        var native = Part(source, "xl/worksheets/sheet1.xml");
        var column = ReadCell(native, "E4").Element(Spreadsheet + "f")!;
        var row = ReadCell(native, "J4").Element(Spreadsheet + "f")!;
        var both = ReadCell(native, "E10").Element(Spreadsheet + "f")!;
        Assert.Equal("dataTable", (string?)both.Attribute("t"));
        Assert.Equal("E10:F11", (string?)both.Attribute("ref"));
        Assert.Equal("A2", (string?)both.Attribute("r1"));
        Assert.Equal("B2", (string?)both.Attribute("r2"));
        Assert.Equal("1", (string?)both.Attribute("dt2D"));
        Assert.Equal("0", (string?)column.Attribute("dtr"));
        Assert.Equal("1", (string?)row.Attribute("dtr"));
        Assert.Null(ReadCell(native, "E11").Element(Spreadsheet + "f"));

        await using var work = await Open(source, Format.Xlsx);
        Assert.Equal(3, ExcelSdk.GetDataTables(work, sheet).Length);
        Assert.Equal(121, Read(work, sheet, "A6").Value.Number);
        Write(work, sheet, "B2", new("7"));
        Assert.False(work.PreviewSave(Format.Xlsx).RequiresConfirmation);
        byte[] saved = await Save(work, Format.Xlsx);
        var patched = Part(saved, "xl/worksheets/sheet1.xml");
        Assert.True(XNode.DeepEquals(column, ReadCell(patched, "E4").Element(Spreadsheet + "f")));
        Assert.Equal("28", ReadCell(patched, "E4").Element(Spreadsheet + "v")?.Value);
        Assert.Equal("209", ReadCell(patched, "A6").Element(Spreadsheet + "v")?.Value);
        Assert.Equal(PartBytes(source, "xl/worksheets/sheet2.xml"), PartBytes(saved, "xl/worksheets/sheet2.xml"));
    }

    [Fact]
    public async Task NativeTableCreationDeletionAndUndoPreserveHeadersStylesAndIdentity()
    {
        var (book, sheet) = Model();
        await using var empty = ExcelSdk.FromDocument(book);
        Write(empty, sheet, "E4", new("", Style: new(Bold: true)));
        byte[] source = await Save(empty, Format.Xlsx);
        await using var work = await Open(source, Format.Xlsx);
        Guid tableId = Guid.NewGuid();
        ExcelSdk.SetDataTable(work, sheet, tableId, Area("D3", "F6"), columnInput: Address("A2"));
        Assert.False(work.PreviewSave(Format.Xlsx).RequiresConfirmation);
        await using var reopened = await Open(await Save(work, Format.Xlsx), Format.Xlsx);
        Assert.Equal(tableId, Assert.Single(ExcelSdk.GetDataTables(reopened, sheet)).Id);
        ExcelSdk.DeleteDataTable(reopened, sheet, tableId);
        Assert.Empty(ExcelSdk.GetDataTables(reopened, sheet));
        Assert.True(reopened.Undo());
        Assert.Equal(12, Read(reopened, sheet, "E4").Value.Number);
        Assert.True(reopened.Redo());
        await using var removed = await Open(await Save(reopened, Format.Xlsx), Format.Xlsx);
        Assert.Empty(ExcelSdk.GetDataTables(removed, sheet));
        var cell = ExcelSdk.GetDocument(removed).Sheets[0].Cells[Address("E4")];
        Assert.True(cell.Style?.Bold);
        Assert.Equal("", cell.Input);
        Assert.Equal("=A2*B2", ExcelSdk.GetDocument(removed).Sheets[0].Cells[Address("E3")].Input);
    }

    [Fact]
    public async Task PartialStructureEditsAndCancelledRecalculationAreAtomic()
    {
        var (book, sheet) = Model();
        await using var work = ExcelSdk.FromDocument(book);
        AddTables(work, sheet);
        var before = work.GetSnapshot();
        Assert.Throws<WorksSdkException>(() => Apply(work, new InsertWorksheetAxis(sheet, WorksheetAxis.Row, 4, 1)));
        Assert.Same(before.Document, work.GetSnapshot().Document);
        Apply(work, new InsertWorksheetAxis(sheet, WorksheetAxis.Row, 1, 1));
        var table = ExcelSdk.GetDataTables(work, sheet).Single(item => item.Range == Area("D4", "F7"));
        Assert.Equal(Address("A3"), table.ColumnInput);
        Assert.Equal(12, Read(work, sheet, "E5").Value.Number);
        await ExcelSdk.SetCalculationModeAsync(work, WorkbookCalculationMode.Manual);
        Write(work, sheet, "B3", new("10"));
        before = work.GetSnapshot();
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExcelSdk.RecalculateAsync(work, cancellationToken: cancel.Token, progress: new InlineProgress(progress =>
            {
                if (progress.Completed > 0) cancel.Cancel();
            })));
        Assert.Same(before.Document, work.GetSnapshot().Document);
        Assert.Equal(12, Read(work, sheet, "E5").Value.Number);
        Assert.Equal(10, Read(work, sheet, "B3").Value.Number);
    }

    [Theory]
    [InlineData(Format.Ods)]
    [InlineData(Format.Xls)]
    public async Task FormatsWithoutDataTableDefinitionsExportTheirDisplayedResults(Format format)
    {
        var (book, sheet) = Model();
        await using var work = ExcelSdk.FromDocument(book);
        AddTables(work, sheet);
        Assert.Contains(work.PreviewSave(format).Notices, notice => notice.Code == "EXPORT-DATA-TABLE");
        using var stream = new MemoryStream();
        await work.SaveCopyAsync(stream, format, allowLoss: true);
        await using var reopened = await Open(stream.ToArray(), format);
        var output = ExcelSdk.GetDocument(reopened).Sheets[0];
        Assert.Empty(output.DataTables);
        Assert.Equal(12, Read(reopened, output.Id, "E4").Value.Number);
        Assert.Equal(121, Read(reopened, output.Id, "A6").Value.Number);
    }

    [Fact]
    public async Task InputsRetainBlankTextAndBooleanKindsInsideTheSimulation()
    {
        var sheet = Worksheet.Create("Inputs");
        var cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(Address("A2"), new("7"))
            .Add(Address("E3"), new("=A2+0")).Add(Address("F3"), new("=ISBLANK(A2)"))
            .Add(Address("G3"), new("=ISTEXT(A2)")).Add(Address("H3"), new("=ISLOGICAL(A2)"))
            .Add(Address("D5"), new("letters", CellValueKind.Text))
            .Add(Address("D6"), new("15", CellValueKind.Text)).Add(Address("D7"), new("TRUE", CellValueKind.Boolean));
        await using var work = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet with { Cells = cells }]));
        ExcelSdk.SetDataTable(work, sheet.Id, Guid.NewGuid(), Area("D3", "H7"), columnInput: Address("A2"));
        Assert.Equal(FormulaValue.Numeric(0), Read(work, sheet.Id, "E4").Value);
        Assert.Equal(FormulaValue.Boolean(true), Read(work, sheet.Id, "F4").Value);
        Assert.Equal(FormulaValue.Error("#VALUE!"), Read(work, sheet.Id, "E5").Value);
        Assert.Equal(FormulaValue.Numeric(15), Read(work, sheet.Id, "E6").Value);
        Assert.Equal(FormulaValue.Boolean(true), Read(work, sheet.Id, "G6").Value);
        Assert.Equal(FormulaValue.Numeric(1), Read(work, sheet.Id, "E7").Value);
        Assert.Equal(FormulaValue.Boolean(true), Read(work, sheet.Id, "H7").Value);
        Assert.Equal(FormulaValue.Numeric(7), Read(work, sheet.Id, "A2").Value);
    }

    private static (WorkbookDocument Book, Guid Sheet) Model()
    {
        var input = Worksheet.Create("Inputs");
        var values = new (string Address, string Formula)[]
        {
            ("A2", "2"), ("B2", "3"), ("C2", "=A2*B2"), ("A6", "=SUM(E4:F6)+J4+E10"),
            ("E3", "=A2*B2"), ("F3", "=A2+B2"), ("D4", "4"), ("D5", "5"), ("D6", "6"),
            ("J3", "4"), ("K3", "5"), ("I4", "=A2*B2"), ("I5", "=A2+B2"),
            ("D9", "=A2*B2"), ("E9", "4"), ("F9", "5"), ("D10", "10"), ("D11", "20")
        };
        input = input with { Cells = values.ToImmutableDictionary(item => Address(item.Address), item => new Cell(item.Formula)) };
        return (new(Guid.NewGuid(), [input, Worksheet.Create("Unrelated")]), input.Id);
    }

    private static void AddTables(WorksSession work, Guid sheet)
    {
        ExcelSdk.SetDataTable(work, sheet, Guid.NewGuid(), Area("D3", "F6"), columnInput: Address("A2"));
        ExcelSdk.SetDataTable(work, sheet, Guid.NewGuid(), Area("I3", "K5"), rowInput: Address("A2"));
        ExcelSdk.SetDataTable(work, sheet, Guid.NewGuid(), Area("D9", "F11"), rowInput: Address("A2"), columnInput: Address("B2"));
    }

    private static FormulaInspection Read(WorksSession work, Guid sheet, string address) =>
        new WorkbookCalculation(ExcelSdk.GetDocument(work)).Inspect(sheet, Address(address));

    private static void Write(WorksSession work, Guid sheet, string address, Cell cell) =>
        Apply(work, new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address(address), cell)));

    private static void Apply(WorksSession work, DocumentEdit command) =>
        work.ApplyCommands(new(work.DocumentId, work.GetSnapshot().Revision, Guid.NewGuid(), "tests.data-tables", [command]));

    private static CellRange Area(string start, string end) => new(Address(start), Address(end));

    private static async Task<byte[]> Save(WorksSession session, Format format)
    {
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        return stream.ToArray();
    }

    private static async Task<WorksSession> Open(byte[] bytes, Format format)
    {
        using var stream = new MemoryStream(bytes);
        return await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("DataTables" + DocumentStore.Extension(format)));
    }

    private static byte[] PartBytes(byte[] bytes, string part)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes));
        using var stream = archive.GetEntry(part)!.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static XElement Part(byte[] bytes, string part) => XElement.Load(new MemoryStream(PartBytes(bytes, part)));

    private static XElement ReadCell(XElement sheet, string address) =>
        sheet.Descendants(Spreadsheet + "c").Single(cell => (string?)cell.Attribute("r") == address);

    private sealed class InlineProgress(Action<WorkbookRecalculationProgress> report) : IProgress<WorkbookRecalculationProgress>
    {
        public void Report(WorkbookRecalculationProgress value) => report(value);
    }
}
