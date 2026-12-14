using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class EmbeddedOfficeChartTests
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace Vendor = "urn:example:foreign-chart-provenance";
    private static readonly SlideChart Original = new(WorksheetChartKind.Column, "Regional shipments",
        ["Jan", "Feb", "Mar"], [new("Actual", [13, 9, 31], "#4064A0")], CategoryAxisTitle: "Month");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppendedChartRemainsEditableAcrossSavesAndReopen(bool word)
    {
        string path = NewPath(word);
        try
        {
            await using (var blank = word ? WordSdk.Create() : PowerPointSdk.Create())
                await blank.SaveAsync(path);
            Guid id;
            Dictionary<string, byte[]> first;
            await using (var opened = await Open(path, word))
            {
                id = Paste(opened, word, Original);
                await opened.SaveAsync(path);
                first = Parts(await File.ReadAllBytesAsync(path));
                var restyled = Original with
                {
                    Title = "Updated shipments", ShowDataLabels = true,
                    Series = [new("Actual", [17, null, 31], "#9255B2")]
                };
                Assert.True(ReplaceChart(opened, word, id, restyled).Changed);
                Assert.True(opened.Undo());
                Assert.True(Original.HasSameData(Chart(opened, word, id)));
                Assert.True(opened.Redo());
                AssertNativeSave(opened, path, word);
                await opened.SaveAsync(path);
                Assert.True(restyled.HasSameData(Chart(opened, word, id)));
            }

            await using (var reopened = await Open(path, word))
            {
                var revised = Chart(reopened, word, id) with
                {
                    Kind = WorksheetChartKind.Line, Title = "Forecast and actual", ShowLegend = false, ValueAxisTitle = "Units",
                    Categories = ["001", "=1+1", "May", "Jun"],
                    Series = [new("Actual", [17, null, 35, 42], "#9255B2"), new("Plan", [19, 26, 32, 40], "#34776C")]
                };
                Assert.True(ReplaceChart(reopened, word, id, revised).Changed);
                AssertNativeSave(reopened, path, word);
                await reopened.SaveAsync(path);
                var saved = Parts(await File.ReadAllBytesAsync(path));
                string chartPart = ChartPart(saved), bookPart = BookPart(saved);
                Assert.Equal(first.Keys.Order(), saved.Keys.Order());
                foreach (var (name, bytes) in first)
                    if (name != chartPart && name != bookPart) Assert.Equal(bytes, saved[name]);
                var xml = Xml(saved[chartPart]);
                Assert.Single(xml.Descendants(C + "lineChart"));
                Assert.Contains(xml.Descendants(C + "f"), item => item.Value == "ChartData!$C$2:$C$5");
                await using var excel = await ExcelSdk.OpenAsync(new MemoryStream(saved[bookPart]), new("chart.xlsx"));
                var data = ExcelSdk.GetDocument(excel).Sheets.Single().Cells;
                Assert.Equal(new Cell("=1+1", CellValueKind.Text), data[new(2, 0)]);
                Assert.False(data.ContainsKey(new(2, 1)));
                Assert.Equal("40", data[new(4, 2)].Input);
                await using var roundTrip = await Open(path, word);
                Assert.True(revised.HasSameData(Chart(roundTrip, word, id)));
            }
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PatchesForeignChartCachesAndBoundCellsWithoutDroppingExtensions(bool word)
    {
        string path = NewPath(word);
        try
        {
            var fixture = await ForeignChart(path, word, formulaValue: false);
            var original = Parts(await File.ReadAllBytesAsync(path));
            string chartPart = ChartPart(original), bookPart = BookPart(original);
            var originalChart = Xml(original[chartPart]);
            var originalWorkbook = Parts(original[bookPart]);
            await using var session = await Open(path, word);
            var updated = Chart(session, word, fixture) with
            {
                Categories = ["Jan", "=9+1", "003"], Series = [new("Plan 2027", [22.75, null, 39], "#4064A0")]
            };
            Assert.True(ReplaceChart(session, word, fixture, updated).Changed);
            AssertNativeSave(session, path, word);
            await session.SaveAsync(path);

            var saved = Parts(await File.ReadAllBytesAsync(path));
            var chart = Xml(saved[chartPart]);
            Assert.Equal(originalChart.Descendants(C + "f").Select(node => node.Value), chart.Descendants(C + "f").Select(node => node.Value));
            Assert.True(XNode.DeepEquals(originalChart.Element(C + "extLst"), chart.Element(C + "extLst")));
            Assert.Equal("0.00", chart.Descendants(C + "numCache").Single().Element(C + "formatCode")!.Value);
            var points = chart.Descendants(C + "numCache").Single().Elements(C + "pt").ToArray();
            Assert.Equal(["0", "2"], points.Select(point => (string?)point.Attribute("idx")));
            Assert.Equal(["22.75", "39"], points.Select(point => point.Element(C + "v")!.Value));
            var workbook = Parts(saved[bookPart]);
            Assert.Equal(originalWorkbook["xl/worksheets/sheet2.xml"], workbook["xl/worksheets/sheet2.xml"]);
            Assert.Equal(originalWorkbook["customXml/chart-data-note.xml"], workbook["customXml/chart-data-note.xml"]);
            foreach (var (name, bytes) in original)
                if (name != chartPart && name != bookPart && name != "jalium/identities.xml")
                    Assert.Equal(bytes, saved[name]);
            await using (var excel = await ExcelSdk.OpenAsync(new MemoryStream(saved[bookPart]), new("data.xlsx")))
            {
                var values = ExcelSdk.GetDocument(excel).Sheets[0].Cells;
                Assert.Equal("Plan 2027", values[new(1, 1)].Input);
                Assert.Equal(new Cell("=9+1", CellValueKind.Text), values[new(4, 4)]);
                Assert.Equal("22.75", values[new(8, 3)].Input);
                Assert.False(values.ContainsKey(new(8, 4)));
                Assert.Equal("39", values[new(8, 5)].Input);
            }
            await using var reopened = await Open(path, word);
            Assert.True(updated.HasSameData(Chart(reopened, word, fixture)));
            Assert.True(ReplaceChart(reopened, word, fixture, updated with { Title = "New title" }).Changed);
            var preview = reopened.PreviewSave(path);
            Assert.True(preview.RequiresConfirmation);
            Assert.Contains(preview.Notices, notice => notice.Code == (word ? "DOC-PACKAGE-CHART" : "PPT-PACKAGE-CHART") &&
                notice.Targets.Any(target => target.ObjectId == fixture));
            await Assert.ThrowsAsync<WorksSdkException>(() => reopened.SaveAsync(path, new(AllowLoss: true)));
            Assert.Equal(saved[chartPart], Parts(await File.ReadAllBytesAsync(path))[chartPart]);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditsValuesWhileLeavingNativeNumericCategoryReferencesIntact(bool word)
    {
        string path = NewPath(word);
        try
        {
            Guid id = await ForeignChart(path, word, formulaValue: false, numericLabels: true);
            var original = Parts(await File.ReadAllBytesAsync(path));
            string part = ChartPart(original);
            var categories = Xml(original[part]).Descendants(C + "cat").Single();
            await using var session = await Open(path, word);
            var chart = Chart(session, word, id);
            Assert.Equal(["2025", "2026", "2027"], chart.Categories.ToArray());
            var changed = chart with { Series = [chart.Series[0] with { Values = [26, null, 40] }] };
            Assert.True(ReplaceChart(session, word, id, changed).Changed);
            AssertNativeSave(session, path, word);
            await session.SaveAsync(path);
            var saved = Parts(await File.ReadAllBytesAsync(path));
            Assert.True(XNode.DeepEquals(categories, Xml(saved[part]).Descendants(C + "cat").Single()));
            await using var reopened = await Open(path, word);
            Assert.True(changed.HasSameData(Chart(reopened, word, id)));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreservesFormulaDrivenSourceWorkbooksWhenAnEditRequiresACopy(bool word)
    {
        string path = NewPath(word);
        try
        {
            Guid id = await ForeignChart(path, word, formulaValue: true);
            var original = await File.ReadAllBytesAsync(path);
            await using var session = await Open(path, word);
            var chart = Chart(session, word, id);
            Assert.True(ReplaceChart(session, word, id, chart with { Series = [chart.Series[0] with { Values = [30, 9, 31] }] }).Changed);
            var preview = session.PreviewSave(path);
            Assert.Contains(preview.Notices, notice => notice.Code == (word ? "DOC-PACKAGE-CHART" : "PPT-PACKAGE-CHART"));
            await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(path, new(AllowLoss: true)));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }

    private static async Task<Guid> ForeignChart(string path, bool word, bool formulaValue, bool numericLabels = false)
    {
        Guid id;
        await using (var initial = word ? WordSdk.Create() : PowerPointSdk.Create())
        {
            id = Paste(initial, word, Original);
            await initial.SaveAsync(path);
        }

        var cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(1, 1), new("Actual", CellValueKind.Text));
        for (int index = 0; index < 3; index++)
        {
            cells = cells.Add(new(4, index + 3), numericLabels ? new((2025 + index).ToString(), CellValueKind.Number) :
                new(Original.Categories[index], CellValueKind.Text));
            cells = cells.Add(new(8, index + 3), formulaValue && index == 0 ? new("=10+3") :
                new(Original.Series[0].Values[index]!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number));
        }
        var chartSheet = Worksheet.Create("Client's Data") with { Cells = cells };
        var audit = Worksheet.Create("Audit") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("Keep this sheet")) };
        await using var excel = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [chartSheet, audit]));
        using var embedded = new MemoryStream();
        await excel.SaveCopyAsync(embedded, Format.Xlsx);
        embedded.Position = 0;
        using (var workbook = new ZipArchive(embedded, ZipArchiveMode.Update, leaveOpen: true))
        using (var extra = workbook.CreateEntry("customXml/chart-data-note.xml").Open())
            extra.Write("<note xmlns=\"urn:example:foreign-data\">Keep the workbook note</note>"u8);
        var original = Parts(await File.ReadAllBytesAsync(path));
        string chartPart = ChartPart(original), bookPart = BookPart(original);
        var chart = Xml(original[chartPart]);
        var series = chart.Descendants(C + "ser").Single();
        series.Element(C + "tx")!.Descendants(C + "f").Single().Value = "'Client''s Data'!$B$2";
        series.Element(C + "cat")!.Descendants(C + "f").Single().Value = "'Client''s Data'!$D$5:$F$5";
        series.Element(C + "val")!.Descendants(C + "f").Single().Value = "'Client''s Data'!$D$9:$F$9";
        series.Descendants(C + "formatCode").Single().Value = "0.00";
        if (numericLabels)
        {
            var category = series.Element(C + "cat")!.Element(C + "strRef")!;
            var cache = category.Element(C + "strCache")!;
            category.Name = C + "numRef";
            cache.Name = C + "numCache";
            cache.AddFirst(new XElement(C + "formatCode", "0"));
            foreach (var (index, point) in cache.Elements(C + "pt").Index())
                point.Element(C + "v")!.Value = (2025 + index).ToString();
        }
        chart.Add(new XElement(C + "extLst", new XElement(C + "ext", new XAttribute("uri", Vendor.NamespaceName),
            new XElement(Vendor + "provenance", "Preserve this chart extension"))));
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        Replace(zip, bookPart, stream => stream.Write(embedded.ToArray()));
        Replace(zip, chartPart, stream => chart.Save(stream, System.Xml.Linq.SaveOptions.DisableFormatting));
        return id;
    }

    private static Guid Paste(WorksSession session, bool word, SlideChart chart)
    {
        var source = new WorksChartClipboard(chart, 325, 185, "Editable shipments", []);
        if (word)
        {
            var preview = WordSdk.PreviewPasteChart(session, WordSdk.GetDocument(session).Paragraphs[0].Id, source);
            Assert.True(WordSdk.PasteChart(session, preview, WorksPasteFormatting.KeepSource).Changed);
            return preview.FigureId;
        }
        var plan = PowerPointSdk.PreviewPasteChart(session, PowerPointSdk.GetDocument(session).Slides[0].Id, source);
        Assert.True(PowerPointSdk.PasteChart(session, plan, WorksPasteFormatting.KeepSource).Changed);
        return plan.ObjectId;
    }

    private static SlideChart Chart(WorksSession session, bool word, Guid id) =>
        word ? WordSdk.GetChart(session, id) : PowerPointSdk.GetChart(session, PowerPointSdk.GetDocument(session).Slides[0].Id, id);

    private static EditResult ReplaceChart(WorksSession session, bool word, Guid id, SlideChart chart) =>
        word ? WordSdk.SetChart(session, id, chart) : PowerPointSdk.SetChart(session, PowerPointSdk.GetDocument(session).Slides[0].Id, id, chart);

    private static Task<WorksSession> Open(string path, bool word) => word ? WordSdk.OpenAsync(path) : PowerPointSdk.OpenAsync(path);

    private static string NewPath(bool word) => Path.Combine(Path.GetTempPath(), $"embedded-chart-{Guid.NewGuid():N}" + (word ? ".docx" : ".pptx"));

    private static void AssertNativeSave(WorksSession session, string path, bool word)
    {
        var preview = session.PreviewSave(path);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == (word ? "DOC-PACKAGE-PRESERVED" : "PPT-PACKAGE-PRESERVED"));
    }

    private static string ChartPart(Dictionary<string, byte[]> parts) =>
        Assert.Single(parts.Keys, name => name.Contains("/charts/", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal));

    private static string BookPart(Dictionary<string, byte[]> parts) =>
        Assert.Single(parts.Keys, name => name.EndsWith(".xlsx", StringComparison.Ordinal));

    private static Dictionary<string, byte[]> Parts(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        return zip.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var stream = entry.Open();
            using var output = new MemoryStream();
            stream.CopyTo(output);
            return output.ToArray();
        });
    }

    private static XElement Xml(byte[] bytes) => XElement.Load(new MemoryStream(bytes), LoadOptions.PreserveWhitespace);

    private static void Replace(ZipArchive zip, string part, Action<Stream> write)
    {
        zip.GetEntry(part)!.Delete();
        using var stream = zip.CreateEntry(part).Open();
        write(stream);
    }
}
