using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class OpenDocumentSpreadsheetTests
{
    [Fact]
    public async Task PreservesWorkbookSemanticsAndRevisionAcrossXlsxAndOds()
    {
        var amounts = Worksheet.Create("Operations Q1");
        var rates = Worksheet.Create("Tax 'Rates' 2026");
        var band = new WorksheetMerge(Guid.NewGuid(), new(new(7, 0), new(8, 1)));
        var note = new WorksheetNote(Guid.NewGuid(), "Review", "Initial review");
        var format = new CellStyle(Bold: true, Color: "#FFFFFF", Fill: "#2E6384", NumberFormat: CellNumberFormat.Currency)
            { NumberFormatCode = "\"$\"#,##0.00" };
        amounts = amounts with
        {
            Cells = amounts.Cells.Add(new(0, 0), new("Quarter")).Add(new(0, 1), new("Budget"))
                .Add(new(1, 0), new("Q1")).Add(new(1, 1), new("100.25", CellValueKind.Number, format))
                .Add(new(2, 0), new("Q2")).Add(new(2, 1), new("225", CellValueKind.Number, format))
                .Add(new(1, 2), new("=SUM(Amounts)*'Tax ''Rates'' 2026'!$B$2"))
                .Add(new(2, 2), new("=0015", CellValueKind.Text))
                .Add(new(3, 2), new("汉字  Q1\t2\n😀", CellValueKind.Text)),
            Merges = [band], Notes = amounts.Notes.Add(new(1, 1), note),
            RowHeights = amounts.RowHeights.Add(2, 27), DefaultRowHeight = 15,
            ColumnWidths = amounts.ColumnWidths.Add(1, 18)
        };
        rates = rates with { Cells = rates.Cells.Add(new(1, 1), new("0.1", CellValueKind.Number,
            new(NumberFormat: CellNumberFormat.Percent) { NumberFormatCode = "0.0%" })) };
        var definition = new WorkbookDefinedName(Guid.NewGuid(), "Amounts", null, "='Operations Q1'!$B$2:$B$3");
        var book = new WorkbookDocument(Guid.NewGuid(), [amounts, rates]) { DefinedNames = [definition] };
        var chart = WorksheetCharts.FromSelection(book, amounts.Id, new(new(0, 0), new(2, 1)), WorksheetChartKind.Column, "Quarterly forecast");
        book = book with { Sheets = book.Sheets.SetItem(0, amounts with { Charts = [chart] }) };
        await using var session = ExcelSdk.FromDocument(book);
        using var original = new MemoryStream();
        await session.SaveCopyAsync(original, Format.Xlsx);
        original.Position = 0;
        await using var fromXlsx = await ExcelSdk.OpenAsync(original, new WorksOpenOptions("Source.xlsx"));
        var savedBefore = ExcelSdk.GetDocument(fromXlsx);
        var sourceSheet = savedBefore.Sheets[0];
        var update = new SetCells(sourceSheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1),
            sourceSheet.Cells[new(1, 1)] with { Input = "125.25" }));
        var revision = fromXlsx.GetSnapshot().Revision;
        Assert.True(fromXlsx.ApplyCommands(new(fromXlsx.DocumentId, revision, Guid.NewGuid(), "ods.test", [update])).Changed);

        using var copy = new MemoryStream();
        var preview = fromXlsx.PreviewSave(Format.Ods);
        Assert.All(preview.Notices.Where(item => item.Impact == CompatibilityImpact.PotentialLoss),
            item => Assert.Contains(item.Code, new[] { "EXPORT-ODS-CHART-STYLE", "EXPORT-ODS-NAMED-STYLE", "EXPORT-ODS-PRINT" }));
        var receipt = await fromXlsx.SaveCopyAsync(copy, Format.Ods, allowLoss: preview.RequiresConfirmation);
        Assert.Equal(fromXlsx.GetSnapshot().Revision, receipt.Revision);
        Assert.Equal(Format.Ods, receipt.Format);
        using (var package = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var chartPart = package.GetEntry("Object 1/content.xml")!.Open();
            XNamespace odfChart = "urn:oasis:names:tc:opendocument:xmlns:chart:1.0";
            var odfSeries = Assert.Single(XElement.Load(chartPart).Descendants(odfChart + "series"));
            Assert.Equal("'Operations Q1'.$B$2:.$B$3", (string?)odfSeries.Attribute(odfChart + "values-cell-range-address"));
            using var workbookPart = package.GetEntry("content.xml")!.Open();
            XNamespace odfTable = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
            Assert.All(XElement.Load(workbookPart).Descendants(odfTable + "table"),
                sheet => Assert.NotEmpty(sheet.Elements(odfTable + "table-column")));
        }
        copy.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("Misleading.xlsx"));
        Assert.Equal(Format.Ods, reopened.SourceFormat);
        var saved = ExcelSdk.GetDocument(reopened);
        var current = saved.Sheets[0];
        Assert.Equal(savedBefore.Id, saved.Id);
        Assert.Equal(sourceSheet.Id, current.Id);
        Assert.Equal(definition.Id, Assert.Single(saved.DefinedNames).Id);
        Assert.Equal(band.Id, Assert.Single(current.Merges).Id);
        Assert.Equal(note.Id, current.Notes[new(1, 1)].Id);
        Assert.Equal(note.Text, current.Notes[new(1, 1)].Text);
        Assert.Equal(new CellRange(new(7, 0), new(8, 1)), current.Merges[0].Range);
        Assert.Equal(27, current.RowHeights[2]);
        Assert.True(current.ColumnWidths[1] > 17);
        Assert.Equal(15, current.DefaultRowHeight);
        Assert.Equal("=0015", current.Cells[new(2, 2)].Input);
        Assert.Equal(CellValueKind.Text, current.Cells[new(2, 2)].ValueKind);
        Assert.Equal("汉字  Q1\t2\n😀", current.Cells[new(3, 2)].Input);
        Assert.Equal("#2E6384", current.Cells[new(1, 1)].Style?.Fill);
        Assert.True(current.Cells.Count < 30);
        Assert.Equal(35.025, new WorkbookCalculation(saved).Value(current.Id, new(1, 2)).Number, 10);
        Assert.Equal(chart.Id, Assert.Single(current.Charts).Id);
        Assert.Equal(chart.Series[0].Id, Assert.Single(current.Charts[0].Series).Id);
        Assert.Equal("Quarterly forecast", current.Charts[0].Title);
        Assert.EndsWith("!$B$2:$B$3", current.Charts[0].Series[0].Values.Formula);
    }

    [Fact]
    public async Task WholeRowsAndColumnsStayEditableInOpenFormulaWithoutLossConfirmation()
    {
        var sheet = Worksheet.Create("Summary");
        sheet = sheet with { Cells = sheet.Cells.Add(new(0, 0), new("5")).Add(new(1, 0), new("3"))
            .Add(new(0, 1), new("=SUM(A:A)")).Add(new(0, 2), new("=SUM(2:2)")) };
        await using var original = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Assert.DoesNotContain(original.PreviewSave(Format.Ods).Notices, item => item.Code == "EXPORT-ODS-FORMULA");
        using var output = new MemoryStream();
        await original.SaveCopyAsync(output, Format.Ods);
        output.Position = 0;
        await using var converted = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("Summary.ods"));
        var document = ExcelSdk.GetDocument(converted);
        var stored = document.Sheets.Single();
        Assert.True(stored.Cells[new(0, 1)].IsFormula);
        Assert.True(stored.Cells[new(0, 2)].IsFormula);
        var updated = stored with { Cells = stored.Cells.SetItem(new(1, 0), new("7")) };
        var engine = new WorkbookCalculation(document with { Sheets = [updated] });
        Assert.Equal(FormulaValue.Numeric(12), engine.Value(stored.Id, new(0, 1)));
        Assert.Equal(FormulaValue.Numeric(7), engine.Value(stored.Id, new(0, 2)));
    }

    [Fact]
    public async Task ReportsUnmappedFormulaWithCellLocationAndExportsItsCalculatedValueToConfirmedCopy()
    {
        var sheet = Worksheet.Create("Summary");
        sheet = sheet with { Cells = sheet.Cells.Add(new(0, 0), new("5")).Add(new(0, 1), new("=@A1")) };
        await using var original = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var preview = original.PreviewSave(Format.Ods);
        Assert.Contains(preview.Notices, item => item.Code == "EXPORT-ODS-FORMULA" && item.Location == "Summary!B1");
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => original.SaveCopyAsync(output, Format.Ods));
        await original.SaveCopyAsync(output, Format.Ods, allowLoss: true);
        output.Position = 0;
        await using var converted = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("Result.ods"));
        var stored = ExcelSdk.GetDocument(converted).Sheets.Single().Cells[new(0, 1)];
        Assert.False(stored.IsFormula);
        Assert.Equal("5", stored.Input);
    }

    [Fact]
    public async Task KeepsOpaqueOdsPartsInTheSourceWhenAnEditedCopyIsNeeded()
    {
        var sheet = Worksheet.Create("Summary");
        byte[] bytes;
        using (var memory = new MemoryStream())
        {
            await using var seed = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
            await seed.SaveCopyAsync(memory, Format.Ods);
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Update, leaveOpen: true))
            using (var part = zip.CreateEntry("Extensions/review.xml").Open())
                part.Write("<review />"u8);
            bytes = memory.ToArray();
        }
        string path = Path.Combine(Path.GetTempPath(), $"works-ods-{Guid.NewGuid():N}.ods");
        await File.WriteAllBytesAsync(path, bytes);
        try
        {
            await using var original = await ExcelSdk.OpenAsync(path);
            Assert.Contains(original.Compatibility, item => item.Code == "ODS-PART" && item.Location == "Extensions/review.xml");
            using var exact = new MemoryStream();
            await original.SaveCopyAsync(exact, Format.Ods);
            Assert.Equal(bytes, exact.ToArray());
            var change = new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(0, 0), new("Reviewed")));
            Assert.True(original.ApplyCommands(new(original.DocumentId, original.GetSnapshot().Revision, Guid.NewGuid(), "ods.test", [change])).Changed);
            await Assert.ThrowsAsync<WorksSdkException>(() => original.SaveAsync(path, new Jalium.Works.Engine.SaveOptions(AllowLoss: true)));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            using var confirmed = new MemoryStream();
            await original.SaveCopyAsync(confirmed, Format.Ods, allowLoss: true);
            confirmed.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(confirmed, new WorksOpenOptions("Reviewed.ods"));
            Assert.Equal("Reviewed", ExcelSdk.GetDocument(reopened).Sheets[0].Cells[new(0, 0)].Input);
        }
        finally { File.Delete(path); }
    }
}
