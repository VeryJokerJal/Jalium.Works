using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetChartSheetTests
{
    private static readonly CellAddress A1 = new(0, 0), A2 = new(1, 0);

    [Fact]
    public async Task MoveKeepsIdentityScopedSourcesAndUndoThenEmbedsOnASeparateGrid()
    {
        var (data, target, original) = Sample();
        original = original with
        {
            Series = [original.Series[0] with { Values = new("=A1:A2"), Categories = new("=LocalLabels", WorksheetChartDataKind.Labels) }]
        };
        data = data with { Charts = [original] };
        var local = new WorkbookDefinedName(Guid.NewGuid(), "LocalLabels", data.Id, "='O''Brien Data'!$B$1:$B$2");
        var book = new WorkbookDocument(Guid.NewGuid(), [data, target]) { DefinedNames = [local] };
        await using var session = ExcelSdk.FromDocument(book);
        Guid pageId = Guid.NewGuid(), commandId = Guid.NewGuid();
        var moved = ExcelSdk.MoveChartToNewSheet(session, data.Id, original.Id, pageId, "Revenue",
            expectedRevision: 0, idempotencyKey: commandId);
        Assert.Equal(moved, ExcelSdk.MoveChartToNewSheet(session, data.Id, original.Id, pageId, "Revenue",
            expectedRevision: 0, idempotencyKey: commandId));
        var onPage = ExcelSdk.GetDocument(session);
        Assert.Equal(new[] { pageId, data.Id, target.Id }, onPage.Sheets.Select(sheet => sheet.Id));
        Assert.Empty(onPage.Sheets[1].Charts);
        var page = onPage.Sheets[0];
        Assert.True(page.IsChartSheet);
        Assert.Empty(page.Cells);
        var chart = Assert.Single(page.Charts);
        Assert.Equal(original.Id, chart.Id);
        Assert.Equal(original.Series[0].Id, chart.Series[0].Id);
        Assert.Equal(WorksheetChartAnchorKind.Absolute, chart.Anchor.Kind);
        Assert.Equal("='O''Brien Data'!A1:A2", chart.Series[0].Values.Formula);
        Assert.Equal("='O''Brien Data'!LocalLabels", chart.Series[0].Categories!.Formula);
        var projection = new WorkbookCalculation(onPage).CalculateChart(pageId, chart);
        Assert.Equal(new[] { 40d, 58d }, projection.Series[0].Values.Points.Select(point => point.Value.Number));
        Assert.Equal(new[] { "Q1", "Q2" }, projection.Series[0].Categories!.Points.Select(point => point.Value.Text));

        Assert.True(session.Undo());
        Assert.Same(book, ExcelSdk.GetDocument(session));
        Assert.True(session.Redo());
        ExcelSdk.RenameWorksheet(session, data.Id, "Actual");
        var updated = ExcelSdk.GetDocument(session);
        Assert.Equal("='Actual'!A1:A2", updated.Sheets[0].Charts[0].Series[0].Values.Formula);
        ExcelSdk.MoveChartToWorksheet(session, pageId, chart.Id, target.Id, new(new(new(3, 4))));
        var embedded = ExcelSdk.GetDocument(session);
        Assert.Equal(new[] { data.Id, target.Id }, embedded.Sheets.Select(sheet => sheet.Id));
        Assert.Equal(chart.Id, embedded.Sheets[1].Charts[0].Id);
        Assert.Equal(new CellAddress(3, 4), embedded.Sheets[1].Charts[0].Anchor.From.Cell);
        Assert.Equal(58d, new WorkbookCalculation(embedded).CalculateChart(target.Id, embedded.Sheets[1].Charts[0])
            .Series[0].Values.Points[1].Value.Number);
        Assert.True(session.Undo());
        Assert.Same(updated, ExcelSdk.GetDocument(session));
    }

    [Theory]
    [InlineData(Format.Xlsx, "xlsx")]
    [InlineData(Format.Works, "jwork")]
    public async Task ChartSheetPersistsAsATabWithNativePageSettingsAndSharedSources(Format format, string extension)
    {
        var (data, target, chart) = Sample();
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [data, target]));
        Guid id = Guid.NewGuid();
        ExcelSdk.AddChartSheet(session, id, "Revenue", chart,
            new WorksheetPrintSettings { Paper = WorksheetPaperSize.Letter, Orientation = WorksheetPageOrientation.Landscape });
        ExcelSdk.SetWorksheetTabColor(session, id, "#4863B2");
        ExcelSdk.MoveWorksheet(session, id, data.Id);
        var copy = ExcelSdk.PreviewCopyWorksheet(session, id, "Revenue comparison");
        ExcelSdk.ApplyWorksheetCopy(session, copy);
        ExcelSdk.SetWorksheetVisibility(session, copy.Result.SheetId, WorksheetVisibility.VeryHidden);
        var tabs = ExcelSdk.SelectWorksheetTabs(session, id, [data.Id, id]);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        if (format == Format.Xlsx)
        {
            using var copyStream = new MemoryStream(bytes.ToArray());
            using var xlsx = SpreadsheetDocument.Open(copyStream, false);
            Assert.Empty(new OpenXmlValidator().Validate(xlsx));
            Assert.Equal(2, xlsx.WorkbookPart!.ChartsheetParts.Count());
            Assert.Equal(2, xlsx.WorkbookPart.WorksheetParts.Count());
        }
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions($"chart-sheet.{extension}"));
        var workbook = ExcelSdk.GetDocument(reopened);
        var page = workbook.Sheets[0];
        var hidden = workbook.Sheets[1];
        Assert.Equal(id, page.Id);
        Assert.True(page.IsChartSheet);
        Assert.Equal("#4863B2", page.TabColor);
        Assert.Equal(WorksheetPageOrientation.Landscape, page.PrintSettings!.Orientation);
        Assert.Equal(WorksheetPaperSize.Letter, page.PrintSettings.Paper);
        Assert.Equal(chart.Id, page.Charts[0].Id);
        Assert.Equal(chart.Series[0].Values.Formula, hidden.Charts[0].Series[0].Values.Formula);
        Assert.NotEqual(chart.Id, hidden.Charts[0].Id);
        Assert.True(hidden.IsChartSheet);
        Assert.Equal(WorksheetVisibility.VeryHidden, hidden.Visibility);
        Assert.Equal(tabs.ActiveSheetId, ExcelSdk.GetWorksheetTabSelection(reopened).ActiveSheetId);
        Assert.Equal(tabs.SelectedSheetIds.ToArray(), ExcelSdk.GetWorksheetTabSelection(reopened).SelectedSheetIds.ToArray());
    }

    [Fact]
    public async Task ViewOnlySaveUpdatesNativeChartSelectionAndPreservesOtherParts()
    {
        var (data, _, chart) = Sample();
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [data]));
        var chartId = Guid.NewGuid();
        ExcelSdk.AddChartSheet(session, chartId, "Revenue", chart);
        string path = Path.Combine(Path.GetTempPath(), $"works-chart-sheet-view-{Guid.NewGuid():N}.xlsx");
        try
        {
            await session.SaveAsync(path);
            using (var package = ZipFile.Open(path, ZipArchiveMode.Update))
            using (var marker = new StreamWriter(package.CreateEntry("xl/extra-chart-sheet.xml").Open()))
                marker.Write("<other/>");

            var before = Parts(path);
            await using var external = await ExcelSdk.OpenAsync(path);
            ExcelSdk.SelectWorksheetTabs(external, chartId, [chartId]);
            Assert.False(external.PreviewSave(path).RequiresConfirmation);
            await external.SaveAsync(path);
            var after = Parts(path);
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            Assert.Equal(new[] { "xl/chartsheets/sheet2.xml", "xl/workbook.xml", "xl/worksheets/sheet1.xml" },
                before.Keys.Where(name => !before[name].SequenceEqual(after[name])).Order());
            await using var reopen = await ExcelSdk.OpenAsync(path);
            Assert.Equal(chartId, ExcelSdk.GetWorksheetTabSelection(reopen).ActiveSheetId);
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            using var body = new MemoryStream(after["xl/chartsheets/sheet2.xml"]);
            Assert.Equal("1", (string?)XElement.Load(body).Descendants(ns + "sheetView").Single().Attribute("tabSelected"));
        }
        finally { File.Delete(path); }

        static Dictionary<string, byte[]> Parts(string path)
        {
            using var package = ZipFile.OpenRead(path);
            return package.Entries.ToDictionary(entry => entry.FullName, entry =>
            {
                using var input = entry.Open();
                using var output = new MemoryStream();
                input.CopyTo(output);
                return output.ToArray();
            }, StringComparer.Ordinal);
        }
    }

    [Fact]
    public async Task MixedSelectionEditsOnlyGridSheetsAndChartGridWritesAreRejected()
    {
        var (data, target, chart) = Sample();
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [data, target]));
        var chartId = Guid.NewGuid();
        ExcelSdk.AddChartSheet(session, chartId, "Revenue", chart);
        var book = ExcelSdk.GetDocument(session);
        var page = book.Sheets[2];
        var group = ExcelSdk.SelectWorksheetTabs(session, data.Id, [data.Id, target.Id, chartId]);
        var edit = ExcelSdk.PreviewWorksheetGroupInput(session, group.SelectedSheetIds,
            ImmutableDictionary<CellAddress, WorksheetCellInput>.Empty.Add(A1, new("63")));
        Assert.Equal(new[] { data.Id, target.Id }, edit.SheetIds);
        ExcelSdk.ApplyWorksheetGroupEdit(session, edit);
        var result = ExcelSdk.GetDocument(session);
        Assert.Same(page, result.Sheets[2]);
        Assert.Equal(63, new WorkbookCalculation(result).CalculateChart(page.Id, chart).Series[0].Values.Points[0].Value.Number);

        var raw = DocumentSession.FromDocument(result);
        Assert.Throws<InvalidOperationException>(() => raw.Execute(new SetCells(chartId,
            ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A1, new Cell("1")))));
        Assert.Throws<InvalidOperationException>(() => raw.Execute(new SetFrozenPane(chartId, new(2, 1))));
        Assert.Throws<InvalidOperationException>(() => raw.Execute(new SetWorksheetChart(chartId, chart.Id, null)));
        Assert.Equal("#REF!", new WorkbookCalculation(result).Value(chartId, A1).Text);
        Assert.Equal(0, raw.Snapshot.Revision);
    }

    [Fact]
    public async Task OnlyVisibleChartPrintsExactlyOnePageWhileHiddenDataRemainsLive()
    {
        var (data, _, chart) = Sample();
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [data]));
        Guid id = Guid.NewGuid();
        ExcelSdk.AddChartSheet(session, id, "Revenue", chart, new WorksheetPrintSettings
        {
            Paper = WorksheetPaperSize.Letter,
            Orientation = WorksheetPageOrientation.Landscape
        });
        ExcelSdk.SetWorksheetVisibility(session, data.Id, WorksheetVisibility.Hidden);
        var snapshot = session.GetSnapshot();
        Assert.Equal(58, new WorkbookCalculation(ExcelSdk.GetDocument(session)).CalculateChart(id, chart).Series[0].Values.Points[1].Value.Number);
        var output = await DocumentOutput.RenderPdfAsync(snapshot, "Revenue");
        Assert.Equal(1, output.PageCount);
        Assert.Contains("Quarterly revenue", await DocumentOutput.ReadPdfTextAsync(output.Bytes.ToImmutableArray(), 1));
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, new(1, 72));
        Assert.True(png.Length > 100);
    }

    private static (Worksheet Data, Worksheet Target, WorksheetChart Chart) Sample()
    {
        var data = Worksheet.Create("O'Brien Data") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A1, new("40", CellValueKind.Number))
                .Add(A2, new("58", CellValueKind.Number)).Add(new(0, 1), new("Q1")).Add(new(1, 1), new("Q2"))
        };
        var target = Worksheet.Create("Forecast");
        var book = new WorkbookDocument(Guid.NewGuid(), [data, target]);
        var chart = WorksheetCharts.FromSelection(book, data.Id, new(A1, A2), WorksheetChartKind.Column,
            "Quarterly revenue", firstRowIsHeader: false, firstColumnIsCategories: false);
        return (data, target, chart);
    }
}
