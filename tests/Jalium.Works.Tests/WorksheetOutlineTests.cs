using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Native = DocumentFormat.OpenXml.Spreadsheet;

namespace Jalium.Works.Tests;

public sealed class WorksheetOutlineTests
{
    [Fact]
    public async Task XlsxAndJworkPreserveNestedCollapseSummaryMarkersAndIndependentHiddenCoordinates()
    {
        var outer = new WorksheetOutlineGroup(WorksheetAxis.Row, 1, 6, 1, true);
        var inner = new WorksheetOutlineGroup(WorksheetAxis.Row, 2, 4, 2, true);
        var columns = new WorksheetOutlineGroup(WorksheetAxis.Column, 1, 2, 1, true);
        var sheet = Sheet() with
        {
            Outline = new([outer, inner, columns]), ManuallyHiddenRows = [2, 6], ManuallyHiddenColumns = [2],
            AutoFilter = new(Range("A1:D8"), [new(0, new WorksheetValueFilter(["Ready"]))])
        };
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var stream = new MemoryStream();
            await original.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == Format.Xlsx)
            {
                using var copy = new MemoryStream(stream.ToArray());
                using var package = SpreadsheetDocument.Open(copy, false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                var xml = package.WorkbookPart!.WorksheetParts.Single().Worksheet!;
                Assert.Equal((byte)2, xml.SheetFormatProperties!.OutlineLevelRow!.Value);
                Assert.Equal(new uint[] { 6, 8 }, xml.Descendants<Native.Row>().Where(row => row.Collapsed?.Value == true)
                    .Select(row => row.RowIndex!.Value));
                Assert.Equal(new uint[] { 2, 3, 4, 5, 6, 7 }, xml.Descendants<Native.Row>()
                    .Where(row => row.Hidden?.Value == true).Select(row => row.RowIndex!.Value));
                var colSummary = Assert.Single(xml.Descendants<Native.Column>(), col => col.Collapsed?.Value == true);
                Assert.Equal(4U, colSummary.Min!.Value);
                Assert.Single(xml.Descendants<Native.Column>(), col => col.Hidden?.Value == true);
            }
            await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Proof" + DocumentStore.Extension(format)));
            var restored = ExcelSdk.GetDocument(reopened).Sheets.Single();
            Assert.Equal(new[] { outer, inner, columns }, ExcelSdk.GetOutline(reopened, restored.Id).Groups);
            Assert.Equal(new[] { 2, 6 }, restored.ManuallyHiddenRows);
            Assert.Equal(new[] { 2 }, restored.ManuallyHiddenColumns);
            var visible = ExcelSdk.GetVisibleSelection(reopened, restored.Id, Range("A1:D8"));
            Assert.Equal(new[] { 0, 7 }, visible.Rows);
            Assert.Equal(new[] { 0, 3 }, visible.Columns);
            long before = reopened.GetSnapshot().Revision;
            var changed = restored.Outline!.SetCollapsed(outer, false).SetCollapsed(columns, false);
            ExcelSdk.SetOutline(reopened, restored.Id, changed, before);
            var partiallyVisible = ExcelSdk.GetVisibleSelection(reopened, restored.Id, Range("A1:D8"));
            Assert.Equal(new[] { 0, 1, 5, 7 }, partiallyVisible.Rows);
            Assert.Equal(new[] { 0, 1, 3 }, partiallyVisible.Columns);
            Assert.Equal(visible.Rows.ToArray(), ExcelSdk.GetVisibleSelection(reopened, restored.Id, Range("A1:D8"), before).Rows);
            Assert.True(reopened.Undo());
            Assert.Equal(new[] { outer, inner, columns }, ExcelSdk.GetOutline(reopened, restored.Id).Groups);
        }
    }

    [Fact]
    public async Task OpensOrdinaryNativeSummaryAboveAndLeftWithoutWorksSidecar()
    {
        using var stream = new MemoryStream();
        using (var file = SpreadsheetDocument.Create(stream, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
        {
            var workbook = file.AddWorkbookPart();
            var sheet = workbook.AddNewPart<WorksheetPart>();
            workbook.Workbook = new Native.Workbook(new Native.Sheets(new Native.Sheet
                { Id = workbook.GetIdOfPart(sheet), SheetId = 1U, Name = "External" }));
            sheet.Worksheet = new Native.Worksheet(
                new Native.SheetProperties(new Native.OutlineProperties { SummaryBelow = false, SummaryRight = false }),
                new Native.SheetFormatProperties { DefaultRowHeight = 15D, OutlineLevelRow = 1, OutlineLevelColumn = 1 },
                new Native.Columns(
                    new Native.Column { Min = 2, Max = 2, Collapsed = true },
                    new Native.Column { Min = 3, Max = 4, Hidden = true, OutlineLevel = 1 }),
                new Native.SheetData(
                    new Native.Row { RowIndex = 2, Collapsed = true },
                    new Native.Row { RowIndex = 3, OutlineLevel = 1, Hidden = true },
                    new Native.Row { RowIndex = 4, OutlineLevel = 1, Hidden = true },
                    new Native.Row { RowIndex = 6, Hidden = true }));
            Assert.Empty(new OpenXmlValidator().Validate(file));
        }
        stream.Position = 0;
        await using var session = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Foreign.xlsx"));
        var actual = ExcelSdk.GetDocument(session).Sheets.Single();
        Assert.False(actual.Outline!.SummaryBelow);
        Assert.False(actual.Outline.SummaryRight);
        Assert.Equal(new[] { new WorksheetOutlineGroup(WorksheetAxis.Row, 2, 3, 1, true),
            new WorksheetOutlineGroup(WorksheetAxis.Column, 2, 3, 1, true) }, actual.Outline.Groups);
        Assert.Equal(new[] { 5 }, actual.ManuallyHiddenRows);
        Assert.Empty(actual.ManuallyHiddenColumns);
    }

    [Fact]
    public async Task SubtotalsCommitInOneRevisionWithOrdinaryDependenciesAndSurviveNativeReopen()
    {
        var source = Worksheet.Create("Sales") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [Address("A1")] = new("Region"), [Address("B1")] = new("Amount"),
                [Address("A2")] = new("North"), [Address("B2")] = new("10"),
                [Address("A3")] = new("north"), [Address("B3")] = new("15"),
                [Address("A4")] = new("South"), [Address("B4")] = new("20"),
                [Address("A5")] = new("South"), [Address("B5")] = new("30")
            }.ToImmutableDictionary()
        };
        var report = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), new("=Sales!B4"))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [source, report]));
        ExcelSdk.InsertSubtotals(session, new(source.Id, Range("A1:B5"), 0, [1]), expectedRevision: 0);
        Assert.Equal(1, session.GetSnapshot().Revision);
        var current = ExcelSdk.GetDocument(session);
        Assert.Equal("=SUBTOTAL(9,B2:B3)", current.Sheets[0].Cells[Address("B4")].Input);
        Assert.Equal("=SUBTOTAL(9,B5:B6)", current.Sheets[0].Cells[Address("B7")].Input);
        Assert.Equal("=Sales!B5", current.Sheets[1].Cells[Address("A1")].Input);
        var calculation = new WorkbookCalculation(current);
        Assert.Equal(25, calculation.Value(source.Id, Address("B4")).Number);
        Assert.Equal(50, calculation.Value(source.Id, Address("B7")).Number);
        var audit = await ExcelSdk.AuditFormulaAsync(session, source.Id, Address("B4"));
        Assert.Contains(audit.Precedents, link => link.Range == Range("B2:B3"));
        Assert.True(session.Undo());
        Assert.Null(ExcelSdk.GetDocument(session).Sheets[0].Outline);
        Assert.True(session.Redo());
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Xlsx);
        file.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("Subtotals.xlsx"));
        var restored = ExcelSdk.GetDocument(reopened);
        Assert.Equal(2, restored.Sheets[0].Outline!.Groups.Length);
        Assert.Equal(25, new WorkbookCalculation(restored).Value(restored.Sheets[0].Id, Address("B4")).Number);
    }

    [Fact]
    public async Task PrintingHidesCollapsedRowsAndColumnsAndUndoRestoresVisibleContent()
    {
        var sheet = Sheet();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var outline = WorksheetOutline.Empty.Group(WorksheetAxis.Row, 2, 4).Group(WorksheetAxis.Column, 1, 2);
        foreach (var group in outline.Groups) outline = outline.SetCollapsed(group, true);
        ExcelSdk.SetOutline(session, sheet.Id, outline);
        using var pdf = new MemoryStream();
        await session.ExportAsync(pdf, "Outline proof");
        var bytes = ImmutableArray.CreateRange(pdf.ToArray());
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync(bytes, "VisibleAnchor"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(bytes, "HiddenRowProof"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(bytes, "HiddenColumnProof"));
        Assert.True(session.Undo());
        using var expanded = new MemoryStream();
        await session.ExportAsync(expanded, "Outline proof");
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync(ImmutableArray.CreateRange(expanded.ToArray()), "HiddenColumnProof"));
    }

    [Fact]
    public void StructuralEditsRebaseOutlineAndProjection()
    {
        var outline = WorksheetOutline.Empty.Group(WorksheetAxis.Row, 6, 12).Group(WorksheetAxis.Row, 8, 10)
            .Group(WorksheetAxis.Column, 3, 6);
        outline = outline.SetCollapsed(outline.Groups[1], true);
        var sheet = Sheet() with { Outline = outline, ManuallyHiddenColumns = [7] };
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        session.Execute(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 8, 2));
        session.Execute(new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Column, 3, 1));
        var actual = Assert.IsType<WorkbookDocument>(session.Snapshot.Document).Sheets[0];
        Assert.Equal(new[] { new WorksheetOutlineGroup(WorksheetAxis.Row, 6, 14, 1),
            new WorksheetOutlineGroup(WorksheetAxis.Row, 10, 12, 2, true),
            new WorksheetOutlineGroup(WorksheetAxis.Column, 3, 5, 1) }, actual.Outline!.Groups);
        Assert.Equal(new[] { 6 }, actual.ManuallyHiddenColumns);
        Assert.Throws<InvalidDataException>(() => actual.Outline.Group(WorksheetAxis.Row, 9, 16));
    }

    private static Worksheet Sheet() => Worksheet.Create("Ledger") with
    {
        Cells = new Dictionary<CellAddress, Cell>
        {
            [Address("A1")] = new("Status"), [Address("D1")] = new("VisibleAnchor"),
            [Address("A2")] = new("Ready"), [Address("A3")] = new("Hold"), [Address("A4")] = new("Ready"),
            [Address("A5")] = new("Ready"), [Address("A6")] = new("Ready"), [Address("A7")] = new("Ready"),
            [Address("A8")] = new("Ready"), [Address("D3")] = new("HiddenRowProof"),
            [Address("C8")] = new("HiddenColumnProof")
        }.ToImmutableDictionary()
    };

    private static CellAddress Address(string text) => CellAddress.TryParse(text, out var address) ? address : throw new InvalidDataException();
    private static CellRange Range(string text)
    {
        string[] bounds = text.Split(':');
        return new(Address(bounds[0]), Address(bounds[^1]));
    }
}
