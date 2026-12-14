using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using Deck = Jalium.Works.Engine.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideChartTests
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Theory]
    [InlineData(WorksheetChartKind.Column, WorksheetChartGrouping.Standard)]
    [InlineData(WorksheetChartKind.Bar, WorksheetChartGrouping.Standard)]
    [InlineData(WorksheetChartKind.Line, WorksheetChartGrouping.Standard)]
    [InlineData(WorksheetChartKind.Area, WorksheetChartGrouping.Standard)]
    [InlineData(WorksheetChartKind.Pie, WorksheetChartGrouping.Standard)]
    [InlineData(WorksheetChartKind.Doughnut, WorksheetChartGrouping.Standard)]
    [InlineData(WorksheetChartKind.Column, WorksheetChartGrouping.Stacked)]
    [InlineData(WorksheetChartKind.Bar, WorksheetChartGrouping.PercentStacked)]
    [InlineData(WorksheetChartKind.Line, WorksheetChartGrouping.Stacked)]
    [InlineData(WorksheetChartKind.Area, WorksheetChartGrouping.PercentStacked)]
    public async Task EditableNativeChartsHaveSynchronizedCacheAndWorkbookAndRoundTrip(WorksheetChartKind kind,
        WorksheetChartGrouping grouping)
    {
        var (slide, original) = Create(Chart(kind));
        await using var session = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide]));
        var chart = original.Chart!;
        chart = chart with
        {
            Grouping = grouping, Series = chart.Series.SetItem(0, chart.Series[0] with { Values = [22.5, null, -5, 17] })
        };
        var edit = PowerPointSdk.SetChart(session, slide.Id, original.Id, chart);
        Assert.Equal(1, edit.Revision);
        Assert.True(session.Undo());
        Assert.True(original.Chart!.HasSameData(PowerPointSdk.GetChart(session, slide.Id, original.Id)));
        Assert.True(session.Redo());
        Assert.True(chart.HasSameData(PowerPointSdk.GetChart(session, slide.Id, original.Id)));

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Engine.DocumentFormat.Pptx);
        copy.Position = 0;
        using (var pptx = Pptx.Open(copy, false))
        {
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2016).Validate(pptx).Select(issue => issue.Description));
            var part = Assert.Single(pptx.PresentationPart!.SlideParts.Single().ChartParts);
            var embedded = Assert.Single(part.Parts.Select(pair => pair.OpenXmlPart).OfType<EmbeddedPackagePart>());
            using var stream = Rewindable(embedded.GetStream());
            using var workbook = SpreadsheetDocument.Open(stream, false);
            Assert.Empty(new OpenXmlValidator().Validate(workbook).Select(issue => issue.Description));
        }
        copy.Position = 0;
        using (var zip = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true))
        {
            var chartXml = XDocument.Load(zip.Entries.Single(entry => entry.FullName.StartsWith("ppt/charts/") && !entry.FullName.Contains("_rels/")).Open());
            var source = chartXml.Descendants(C + "val").First().Element(C + "numRef")!;
            Assert.Equal("ChartData!$B$2:$B$5", source.Element(C + "f")!.Value);
            Assert.Equal(new[] { "22.5", "-5", "17" }, source.Descendants(C + "pt").Select(node => node.Value));
            using var book = new ZipArchive(Rewindable(zip.Entries.Single(entry => entry.FullName.EndsWith(".xlsx")).Open()));
            var cells = XDocument.Load(book.GetEntry("xl/worksheets/sheet1.xml")!.Open()).Descendants(S + "c").ToArray();
            Assert.Equal("22.5", cells.Single(cell => (string?)cell.Attribute("r") == "B2").Element(S + "v")!.Value);
            Assert.DoesNotContain(cells, cell => (string?)cell.Attribute("r") == "B3");
            Assert.Equal("-5", cells.Single(cell => (string?)cell.Attribute("r") == "B4").Element(S + "v")!.Value);
        }
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("editable.pptx"));
        Assert.Empty(reopened.Compatibility);
        var shape = PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0];
        Assert.Equal(original.Id, shape.Id);
        Assert.Equal(original.Bounds, shape.Bounds);
        Assert.Equal(original.AlternateText, shape.AlternateText);
        Assert.True(chart.HasSameData(shape.Chart));

        using var internalCopy = new MemoryStream();
        await reopened.SaveCopyAsync(internalCopy, Engine.DocumentFormat.Works);
        internalCopy.Position = 0;
        await using var editable = await PowerPointSdk.OpenAsync(internalCopy, new("editable.jwork"));
        Assert.True(chart.HasSameData(PowerPointSdk.GetChart(editable, slide.Id, original.Id)));
    }

    [Fact]
    public async Task EditedWorkbookValuesReplaceStaleCacheAndChartTextReachesFixedLayout()
    {
        var (slide, original) = Create(Chart(WorksheetChartKind.Line));
        await using var session = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide]));
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Engine.DocumentFormat.Pptx);
        copy.Position = 0;
        using (var zip = new ZipArchive(copy, ZipArchiveMode.Update, leaveOpen: true))
        {
            var source = zip.Entries.Single(entry => entry.FullName.EndsWith(".xlsx"));
            string name = source.FullName;
            using var book = Rewindable(source.Open());
            using (var embedded = new ZipArchive(book, ZipArchiveMode.Update, leaveOpen: true))
            {
                const string worksheet = "xl/worksheets/sheet1.xml";
                XDocument updated;
                using (var data = embedded.GetEntry(worksheet)!.Open()) updated = XDocument.Load(data);
                updated.Descendants(S + "c").Single(cell => (string?)cell.Attribute("r") == "B2").Element(S + "v")!.Value = "901.25";
                embedded.GetEntry(worksheet)!.Delete();
                using var stream = embedded.CreateEntry(worksheet).Open();
                updated.Save(stream);
            }
            source.Delete();
            using var output = zip.CreateEntry(name).Open();
            book.Position = 0;
            book.CopyTo(output);
        }

        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("updated-data.pptx"));
        var chart = PowerPointSdk.GetChart(reopened, slide.Id, original.Id);
        Assert.Equal(901.25, chart.Series[0].Values[0]);
        Assert.Null(chart.Series[0].Values[1]);
        var layout = await reopened.LayoutAsync();
        Assert.Contains(WorksLayout.GetAccessibilityTree(layout, 1, layout.Pages[0].Bounds).Children,
            child => child.Role == LayoutRole.Chart && child.Name == original.AlternateText);
        foreach (string text in new[] { "Delivery", "Quarter", "Revenue" })
            Assert.NotEmpty(await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, text));
        using var png = new MemoryStream();
        await reopened.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72));
        Assert.True(png.Length > 1_000);

        PowerPointSdk.SetChart(reopened, slide.Id, original.Id, chart with { Title = "Delivery trend corrected" });
        using var saved = new MemoryStream();
        var save = await reopened.SaveCopyAsync(saved, Engine.DocumentFormat.Pptx);
        Assert.Contains(save.Preview.Notices, notice => notice.Code == "PPT-PACKAGE-PRESERVED");
        saved.Position = 0;
        using var normalized = new ZipArchive(saved, ZipArchiveMode.Read);
        var normalizedChart = XDocument.Load(normalized.Entries.Single(entry => entry.FullName.StartsWith("ppt/charts/") &&
            !entry.FullName.Contains("_rels/")).Open());
        Assert.Equal("901.25", normalizedChart.Descendants(C + "numCache").First().Element(C + "pt")!.Value);
        Assert.Contains(normalizedChart.Descendants(C + "title"), title => title.Value == "Delivery trend corrected");
    }

    [Fact]
    public async Task InvalidChartCannotChangeTheRevision()
    {
        var (slide, original) = Create(Chart(WorksheetChartKind.Column));
        await using var session = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide]));
        var chart = original.Chart! with { Series = [new SlideChartSeries("Bad", [double.NaN, 1, 5, null])] };
        var error = Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetChart(session, slide.Id, original.Id, chart));
        Assert.Equal("INVALID_ARGUMENT", error.Diagnostic.Code);
        Assert.Equal(0, session.GetSnapshot().Revision);
    }

    private static (Slide Slide, SlideObject Chart) Create(SlideChart chart)
    {
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Chart, new LogicalBounds(64, 72, 520, 338),
            AlternateText: "Chart of delivery trends") { Chart = chart };
        return (DocumentFactory.CreateSlide() with { Objects = [item] }, item);
    }

    private static SlideChart Chart(WorksheetChartKind kind) => new(kind, "Delivery trend", ["Q1", "", "Q3", "Q4"],
        [new SlideChartSeries("Planned", [14.5, null, 32, 17], kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut ? null : "#3455AC")],
        ShowDataLabels: true, CategoryAxisTitle: kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut ? "" : "Quarter",
        ValueAxisTitle: kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut ? "" : "Revenue");

    private static MemoryStream Rewindable(Stream source)
    {
        using (source)
        {
            var result = new MemoryStream();
            source.CopyTo(result);
            result.Position = 0;
            return result;
        }
    }
}
