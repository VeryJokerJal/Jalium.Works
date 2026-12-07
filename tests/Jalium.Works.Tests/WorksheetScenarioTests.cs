using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetScenarioTests
{
    private static readonly XNamespace SheetXml = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Fact]
    public async Task PreviewKeepsInputsAndHistoryAndAddsAStaticUndoableReport()
    {
        var (book, source, report) = Model();
        var growth = Scenario("Growth", 12, 25);
        var slow = Scenario("Conservative", 6, 18);
        await using var work = ExcelSdk.FromDocument(book);
        ExcelSdk.SetScenario(work, source.Id, growth);
        ExcelSdk.SetScenario(work, source.Id, slow);
        var before = work.GetSnapshot();

        var preview = await ExcelSdk.PreviewScenarioSummaryAsync(work, source.Id, [growth.Id, slow.Id],
            [new(report.Id, A("B2")), new(source.Id, A("D2"))]);
        Assert.Same(before.Document, work.GetSnapshot().Document);
        Assert.Equal(before.Revision, work.GetSnapshot().Revision);
        var summary = preview.Summary;
        Assert.Equal(new[] { "Growth", "Conservative" }, summary.Scenarios.Select(item => item.Name));
        var crossSheet = summary.Rows.Single(row => row.Label == "Totals!B2");
        Assert.Equal(15, crossSheet.Current.Value.Number);
        Assert.Equal(new double[] { 301, 109 }, crossSheet.Values.Select(item => item.Value.Number));
        Assert.Equal(CellNumberFormat.Currency, crossSheet.Format?.NumberFormat);
        var value = summary.Rows.Single(row => row.IsResult && row.Label == "D2");
        Assert.Equal(new double[] { 300, 108 }, value.Values.Select(item => item.Value.Number));
        Assert.Equal(2, Read(work, source.Id, "A2").Number);
        Assert.Equal(7, Read(work, source.Id, "B2").Number);

        ExcelSdk.InsertScenarioSummary(work, preview);
        var inserted = ExcelSdk.GetDocument(work).Sheets[^1];
        Assert.StartsWith("方案摘要", inserted.Name, StringComparison.Ordinal);
        Assert.Equal("Growth", inserted.Cells[A("C4")].Input);
        Assert.Contains(inserted.Cells.Values, cell => cell is { Input: "301", ValueKind: CellValueKind.Number, Style.NumberFormat: CellNumberFormat.Currency });
        Assert.DoesNotContain(inserted.Cells.Values, cell => cell.IsFormula);
        await using var reopened = await Open(await Save(work, Format.Xlsx), Format.Xlsx);
        var persisted = ExcelSdk.GetDocument(reopened).Sheets[^1];
        Assert.Equal(inserted.Id, persisted.Id);
        Assert.Contains(persisted.Cells.Values, cell => cell is { Input: "301", ValueKind: CellValueKind.Number, Style.NumberFormat: CellNumberFormat.Currency });
        Assert.Equal(14, Read(work, source.Id, "D2").Number);
        Assert.True(work.Undo());
        Assert.Equal(2, ExcelSdk.GetDocument(work).Sheets.Length);

        ExcelSdk.ApplyScenario(work, source.Id, growth.Id);
        var applied = ExcelSdk.GetDocument(work);
        Assert.Equal(growth.Id, applied.Sheets[0].ScenarioSet?.ShownId);
        Assert.Equal(300, Read(work, source.Id, "D2").Number);
        Assert.Equal("=2+3", Read(work, source.Id, "C2").Text);
        Assert.False(applied.Sheets[0].Cells[A("C2")].IsFormula);
        Assert.True(applied.Sheets[0].Cells[A("A2")].Style?.Bold);
        Assert.True(work.Undo());
        Assert.Equal(14, Read(work, source.Id, "D2").Number);
        Assert.Null(ExcelSdk.GetDocument(work).Sheets[0].ScenarioSet?.ShownId);
    }

    [Fact]
    public async Task CancellationAndStaleSummariesLeaveTheWorkbookUntouched()
    {
        var (book, source, _) = Model();
        var growth = Scenario("Growth", 12, 25);
        await using var work = ExcelSdk.FromDocument(book);
        ExcelSdk.SetScenario(work, source.Id, growth);
        var before = work.GetSnapshot();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ExcelSdk.PreviewScenarioSummaryAsync(work,
            source.Id, [growth.Id], [], cancellationToken: canceled.Token));
        Assert.Same(before.Document, work.GetSnapshot().Document);
        Assert.Equal(before.Revision, work.GetSnapshot().Revision);

        var preview = await ExcelSdk.PreviewScenarioSummaryAsync(work, source.Id, [growth.Id], []);
        await using var parallel = ExcelSdk.FromDocument(book);
        Assert.Throws<ArgumentException>(() => ExcelSdk.InsertScenarioSummary(parallel, preview));
        ExcelSdk.SetScenario(work, source.Id, growth with { Comment = "Updated" });
        var revised = work.GetSnapshot();
        Assert.Equal("REVISION_CONFLICT",
            Assert.Throws<WorksSdkException>(() => ExcelSdk.InsertScenarioSummary(work, preview)).Diagnostic.Code);
        Assert.Same(revised.Document, work.GetSnapshot().Document);
        Assert.Equal(2, Read(work, source.Id, "A2").Number);
    }

    [Fact]
    public async Task PreviewRecalculatesOrdinaryFormulasAndKeepsManualResultsUntilCalculation()
    {
        var (book, source, _) = Model();
        await using var work = ExcelSdk.FromDocument(book);
        var growth = Scenario("Growth", 12, 25);
        ExcelSdk.SetScenario(work, source.Id, growth);
        await ExcelSdk.SetCalculationModeAsync(work, WorkbookCalculationMode.Manual);

        var preview = await ExcelSdk.PreviewScenarioSummaryAsync(work, source.Id, [growth.Id], [new(source.Id, A("D2"))]);
        Assert.Equal(300, preview.Summary.Rows.Last().Values[0].Value.Number);
        Assert.Equal(14, Read(work, source.Id, "D2").Number);
        ExcelSdk.ApplyScenario(work, source.Id, growth.Id);
        var read = new WorkbookCalculation(ExcelSdk.GetDocument(work)).Inspect(source.Id, A("D2"));
        Assert.Equal(14, read.Value.Number);
        Assert.True(read.NeedsRecalculation);
        await ExcelSdk.RecalculateAsync(work, source.Id);
        Assert.Equal(300, Read(work, source.Id, "D2").Number);
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task ScenarioDefinitionsAndLastAppliedIdRoundTrip(Format format)
    {
        var (book, source, _) = Model();
        var growth = Scenario("Growth", 12, 25) with { Author = "Jalium", Comment = "Expected\nseasonal volume", Locked = true };
        var slow = new WorksheetScenario(Guid.NewGuid(), "Conservative", [
            new(A("A2"), FormulaValue.Numeric(6)) { NativeNumberFormatId = 37 },
            new(A("B2"), FormulaValue.Boolean(false)), new(A("C2"), FormulaValue.Blank), new(A("E2"), FormulaValue.Error("#N/A"))]);
        await using var work = ExcelSdk.FromDocument(book);
        ExcelSdk.SetScenario(work, source.Id, slow);
        ExcelSdk.SetScenario(work, source.Id, growth);
        ExcelSdk.ApplyScenario(work, source.Id, growth.Id);

        var bytes = await Save(work, format);
        if (format == Format.Xlsx)
        {
            var native = Part(bytes, "xl/worksheets/sheet1.xml").Element(SheetXml + "scenarios")!;
            Assert.Equal("1", (string?)native.Attribute("current"));
            Assert.Equal("1", (string?)native.Attribute("show"));
            Assert.Equal("37", (string?)native.Descendants(SheetXml + "inputCells").First().Attribute("numFmtId"));
            Assert.Contains(native.Descendants(SheetXml + "inputCells"), node => (string?)node.Attribute("val") == "=2+3");
        }

        await using var opened = await Open(bytes, format);
        var state = ExcelSdk.GetDocument(opened).Sheets[0].ScenarioSet!;
        Assert.Equal(growth.Id, state.ShownId);
        Assert.Equal(slow.Inputs.ToArray(), state.Items[0].Inputs.ToArray());
        Assert.Equal(growth with { Inputs = state.Items[1].Inputs }, state.Items[1]);
        Assert.Equal(growth.Inputs.ToArray(), state.Items[1].Inputs.ToArray());
        ExcelSdk.DeleteScenario(opened, source.Id, growth.Id);
        Assert.Null(ExcelSdk.GetDocument(opened).Sheets[0].ScenarioSet?.ShownId);
        Assert.Equal(300, Read(opened, source.Id, "D2").Number);
        Assert.True(opened.Undo());
        Assert.Equal(growth.Id, ExcelSdk.GetDocument(opened).Sheets[0].ScenarioSet?.ShownId);
    }

    [Fact]
    public async Task NativeScenarioEditsKeepUnrelatedPackagePartsAndRebaseCoordinates()
    {
        var (book, source, _) = Model();
        await using var seed = ExcelSdk.FromDocument(book);
        var original = await Save(seed, Format.Xlsx);
        await using var work = await Open(original, Format.Xlsx);
        var growth = Scenario("Growth", 12, 25);
        ExcelSdk.SetScenario(work, source.Id, growth);

        Assert.False(work.PreviewSave(Format.Xlsx).RequiresConfirmation);
        var withScenarios = await Save(work, Format.Xlsx);
        Assert.Equal(PartBytes(original, "xl/worksheets/sheet2.xml"), PartBytes(withScenarios, "xl/worksheets/sheet2.xml"));
        await using var reopened = await Open(withScenarios, Format.Xlsx);
        var untouched = Assert.Single(ExcelSdk.GetScenarios(reopened, source.Id));
        Assert.Equal(growth.Id, untouched.Id);
        Edit(reopened, new InsertWorksheetAxis(source.Id, WorksheetAxis.Row, 1, 2));

        Assert.False(reopened.PreviewSave(Format.Xlsx).RequiresConfirmation);
        await using var shifted = await Open(await Save(reopened, Format.Xlsx), Format.Xlsx);
        var updated = Assert.Single(ExcelSdk.GetScenarios(shifted, source.Id));
        Assert.Equal(growth.Id, updated.Id);
        Assert.Equal(A("A4"), updated.Inputs[0].Address);
        ExcelSdk.ApplyScenario(shifted, source.Id, growth.Id);
        Assert.Equal(300, Read(shifted, source.Id, "D4").Number);
        var copyId = Guid.NewGuid();
        Edit(shifted, new CopyWorksheet(source.Id, copyId, "March"));
        var copied = Assert.Single(ExcelSdk.GetScenarios(shifted, copyId));
        Assert.NotEqual(growth.Id, copied.Id);
        Assert.Equal(copied.Id, ExcelSdk.GetDocument(shifted).Sheets.Single(item => item.Id == copyId).ScenarioSet?.ShownId);
    }

    [Fact]
    public async Task CutKeepsMovedInputsWithinTheirWorksheetAndDropsOverwrittenInputs()
    {
        var (book, source, report) = Model();
        var growth = Scenario("Growth", 12, 25);
        await using var work = ExcelSdk.FromDocument(book);
        ExcelSdk.SetScenario(work, source.Id, growth);
        Edit(work, new MoveWorksheetRange(source.Id, new(A("A2"), A("A2")), source.Id, A("B2"), Guid.NewGuid(), AllowOverwrite: true));
        var moved = Assert.Single(ExcelSdk.GetScenarios(work, source.Id));
        Assert.Collection(moved.Inputs,
            input => { Assert.Equal(A("B2"), input.Address); Assert.Equal(12, input.Value.Number); },
            input => Assert.Equal(A("C2"), input.Address));
        Edit(work, new MoveWorksheetRange(source.Id, new(A("B2"), A("B2")), report.Id, A("C5"), Guid.NewGuid()));
        Assert.Equal(A("C2"), Assert.Single(Assert.Single(ExcelSdk.GetScenarios(work, source.Id)).Inputs).Address);
        Assert.Empty(ExcelSdk.GetScenarios(work, report.Id));
        Assert.True(work.Undo());
        Assert.Equal(2, Assert.Single(ExcelSdk.GetScenarios(work, source.Id)).Inputs.Length);
    }

    [Fact]
    public async Task InvalidInputsAndProtectedCellsRejectTheWholeEdit()
    {
        var (book, source, report) = Model();
        var growth = Scenario("Growth", 12, 25);
        var locked = source with
        {
            ScenarioSet = new([growth]),
            Protection = new(),
            Cells = source.Cells.SetItem(A("A2"), new("2", Style: new CellStyle { Locked = false }))
        };
        await using var protectedWorkbook = ExcelSdk.FromDocument(book with { Sheets = [locked, report] });
        var before = protectedWorkbook.GetSnapshot();
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyScenario(protectedWorkbook, source.Id, growth.Id));
        Assert.Same(before.Document, protectedWorkbook.GetSnapshot().Document);
        Assert.Equal(2, Read(protectedWorkbook, source.Id, "A2").Number);

        await using var work = ExcelSdk.FromDocument(book);
        ExcelSdk.SetScenario(work, source.Id, growth);
        var duplicate = growth with { Id = Guid.NewGuid(), Name = "growth" };
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetScenario(work, source.Id, duplicate));
        var oversize = growth with { Inputs = [.. Enumerable.Range(0, 33).Select(row => new WorksheetScenarioInput(new(row, 0), FormulaValue.Numeric(1)))] };
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetScenario(work, source.Id, oversize));
        Assert.Equal(growth.Id, Assert.Single(ExcelSdk.GetScenarios(work, source.Id)).Id);
    }

    private static WorksheetScenario Scenario(string name, int demand, int price) =>
        new(Guid.NewGuid(), name, [new(A("A2"), FormulaValue.Numeric(demand)), new(A("B2"), FormulaValue.Numeric(price)),
            new(A("C2"), FormulaValue.String("=2+3"))]);

    private static (WorkbookDocument Book, Worksheet Source, Worksheet Report) Model()
    {
        var source = Worksheet.Create("Plan") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A("A2"), new("2", Style: new(Bold: true)))
                .Add(A("B2"), new("7")).Add(A("C2"), new("Base")).Add(A("D2"), new("=A2*B2"))
        };
        var report = Worksheet.Create("Totals") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A("B2"), new("=Plan!D2+1", Style: new(NumberFormat: CellNumberFormat.Currency)))
        };
        return (new(Guid.NewGuid(), [source, report]), source, report);
    }

    private static CellAddress A(string address) => CellAddress.TryParse(address, out var result) ? result : throw new ArgumentException(address);

    private static FormulaValue Read(WorksSession work, Guid sheet, string cell) =>
        new WorkbookCalculation(ExcelSdk.GetDocument(work)).Value(sheet, A(cell));

    private static void Edit(WorksSession work, DocumentEdit edit) =>
        work.ApplyCommands(new(work.DocumentId, work.GetSnapshot().Revision, Guid.NewGuid(), "tests.scenarios", [edit]));

    private static async Task<byte[]> Save(WorksSession work, Format format)
    {
        using var stream = new MemoryStream();
        await work.SaveCopyAsync(stream, format);
        return stream.ToArray();
    }

    private static async Task<WorksSession> Open(byte[] bytes, Format format)
    {
        using var input = new MemoryStream(bytes);
        return await ExcelSdk.OpenAsync(input, new WorksOpenOptions("Scenarios" + DocumentStore.Extension(format)));
    }

    private static byte[] PartBytes(byte[] bytes, string name)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes));
        using var entry = archive.GetEntry(name)!.Open();
        using var copy = new MemoryStream();
        entry.CopyTo(copy);
        return copy.ToArray();
    }

    private static XElement Part(byte[] bytes, string name) => XElement.Load(new MemoryStream(PartBytes(bytes, name)));
}
