using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordChartTests
{
    private static readonly XNamespace Charts = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace Workbook = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Theory]
    [InlineData(WorksheetChartGrouping.Standard)]
    [InlineData(WorksheetChartGrouping.Stacked)]
    [InlineData(WorksheetChartGrouping.PercentStacked)]
    public async Task EditsUseStableAnchorAndWriteNativeChartWithEditableEmbeddedWorkbook(WorksheetChartGrouping grouping)
    {
        var (document, figure, original) = CreateChart();
        await using var session = WordSdk.FromDocument(document);
        var chart = original with { Title = "Forecast review", Grouping = grouping, Series = original.Series.SetItem(0,
            original.Series[0] with { Values = [22.5, null, -5, 17] }) };
        var edit = WordSdk.SetChart(session, figure.Root.Id, chart);
        Assert.True(edit.Changed);
        Assert.True(session.Undo());
        Assert.True(original.HasSameData(WordSdk.GetChart(session, figure.Root.Id)));
        Assert.True(session.Redo());

        using var docx = new MemoryStream();
        await session.SaveCopyAsync(docx, WorksFormat.Docx);
        docx.Position = 0;
        using (var package = WordprocessingDocument.Open(docx, false))
        {
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package).Select(item => item.Description));
            var part = Assert.Single(package.MainDocumentPart!.ChartParts);
            var embedded = Assert.Single(part.Parts.Select(edge => edge.OpenXmlPart).OfType<EmbeddedPackagePart>());
            using var bytes = Rewind(embedded.GetStream());
            using var workbook = SpreadsheetDocument.Open(bytes, false);
            Assert.Empty(new OpenXmlValidator().Validate(workbook));
        }
        docx.Position = 0;
        using (var zip = new ZipArchive(docx, ZipArchiveMode.Read, leaveOpen: true))
        {
            var xlsx = Assert.Single(zip.Entries, item => item.FullName.StartsWith("word/embeddings/", StringComparison.Ordinal));
            using var data = Rewind(xlsx.Open());
            using var book = new ZipArchive(data);
            using var sheet = book.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            var values = XDocument.Load(sheet).Descendants(Workbook + "c").ToArray();
            Assert.Equal("22.5", Assert.Single(values, item => (string?)item.Attribute("r") == "B2").Element(Workbook + "v")!.Value);
            Assert.DoesNotContain(values, item => (string?)item.Attribute("r") == "B3");
            using var chartStream = Assert.Single(zip.Entries, item => item.FullName.StartsWith("word/charts/chart", StringComparison.Ordinal)).Open();
            var numRef = XDocument.Load(chartStream).Descendants(Charts + "val").First().Element(Charts + "numRef")!;
            Assert.Equal("ChartData!$B$2:$B$5", numRef.Element(Charts + "f")!.Value);
            Assert.Equal(new[] { "22.5", "-5", "17" }, numRef.Descendants(Charts + "pt").Select(item => item.Value));
        }

        docx.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(docx, new WorksOpenOptions("forecast.docx"));
        Assert.Empty(reopened.Compatibility);
        var actual = Assert.Single(WordSdk.GetFigures(reopened));
        Assert.Equal(figure.Root.Id, actual.Root.Id);
        Assert.Equal(figure.AnchorParagraphId, actual.AnchorParagraphId);
        Assert.Equal(figure.Anchor, actual.Anchor);
        Assert.True(chart.HasSameData(actual.Root.Chart));
        using var model = new MemoryStream();
        await reopened.SaveCopyAsync(model, WorksFormat.Works);
        model.Position = 0;
        await using var working = await WordSdk.OpenAsync(model, new WorksOpenOptions("forecast.jwork"));
        Assert.True(chart.HasSameData(WordSdk.GetChart(working, figure.Root.Id)));
    }

    [Fact]
    public async Task FixedPageReflectsUpdatedChartDataAndSupportsHitTests()
    {
        var (document, figure, original) = CreateChart();
        await using var session = WordSdk.FromDocument(document);
        var before = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Figure chart");
        Assert.Contains("Marketing forecast", await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(before.Bytes), 1));
        var updated = original with
        {
            Title = "Updated revenue", Series = original.Series.SetItem(0, original.Series[0] with { Values = [400, 120, 250, 86] })
        };
        WordSdk.SetChart(session, figure.Root.Id, updated);
        var after = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Figure chart");
        Assert.Contains("Updated revenue", await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(after.Bytes), 1));
        var layout = await WordSdk.LayoutFiguresAsync(session);
        var bounds = Assert.Single(layout.Placements).Bounds;
        Assert.Equal(new WordFigureHit(figure.Root.Id, figure.Root.Id), layout.HitTest(1, bounds.X + 1, bounds.Y + 1));
        using var png = new MemoryStream();
        var exported = await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 72));
        Assert.Equal(500, exported.PixelWidth);
        Assert.True(png.Length > 1_000);
    }

    [Fact]
    public async Task MissingDataSourceUsesCachedEditableCopyAndWarnsBeforeRebuilding()
    {
        var (document, figure, original) = CreateChart();
        await using var session = WordSdk.FromDocument(document);
        using var source = new MemoryStream();
        await session.SaveCopyAsync(source, WorksFormat.Docx);
        using (var package = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
            Assert.Single(package.Entries, entry => entry.FullName.EndsWith(".xlsx", StringComparison.Ordinal)).Delete();
        source.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(source, new WorksOpenOptions("missing-data.docx"));
        Assert.Contains(reopened.Compatibility, notice => notice.Code == "DOC-CHART-SOURCE");
        Assert.True(Assert.Single(WordSdk.GetFigures(reopened)).Root.ChartSourceUnavailable);
        Assert.True(original.HasSameData(WordSdk.GetChart(reopened, figure.Root.Id)));
        Assert.True(WordSdk.SetChart(reopened, figure.Root.Id, original with { Title = "Cached snapshot" }).Changed);
        Assert.False(Assert.Single(WordSdk.GetFigures(reopened)).Root.ChartSourceUnavailable);
        using var rebuilt = new MemoryStream();
        var saved = await reopened.SaveCopyAsync(rebuilt, WorksFormat.Docx, allowLoss: true);
        Assert.Contains(saved.Preview.Notices, notice => notice.Code == "DOC-CHART-SOURCE");
        rebuilt.Position = 0;
        await using var ready = await WordSdk.OpenAsync(rebuilt, new WorksOpenOptions("standalone.docx"));
        Assert.Empty(ready.Compatibility);
        Assert.Equal("Cached snapshot", WordSdk.GetChart(ready, figure.Root.Id).Title);
    }

    [Fact]
    public async Task LinkedObjectUsesLocalPreviewAndMakesTheProjectionExplicit()
    {
        XNamespace word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XNamespace vml = "urn:schemas-microsoft-com:vml", office = "urn:schemas-microsoft-com:office:office";
        XNamespace relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace metadata = "http://schemas.openxmlformats.org/package/2006/relationships";
        using var bitmap = new SKBitmap(20, 12);
        bitmap.Erase(SKColor.Parse("#315847"));
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(png.ToArray());
        var model = TextParagraph.Create("Local preview");
        model = model with { Runs = model.Runs.Add(TextRun.FromPicture(new TextPicture(Guid.NewGuid(), asset.Id, 45, 28))) };
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [model], new())
        { Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset) });
        using var source = new MemoryStream();
        await session.SaveCopyAsync(source, WorksFormat.Docx);
        using (var zip = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
        {
            Edit("word/document.xml", xml =>
            {
                var drawing = Assert.Single(xml.Descendants(word + "drawing"));
                var imageId = drawing.Descendants().Attributes(relationship + "embed").Single().Value;
                drawing.ReplaceWith(new XElement(word + "object",
                    new XElement(vml + "shape", new XAttribute("style", "width:45pt;height:28pt"),
                        new XElement(vml + "imagedata", new XAttribute(relationship + "id", imageId))),
                    new XElement(office + "OLEObject", new XAttribute("Type", "Link"), new XAttribute(relationship + "id", "rIdOpaque"))));
            });
            Edit("word/_rels/document.xml.rels", xml => xml.Root!.Add(new XElement(metadata + "Relationship",
                new XAttribute("Id", "rIdOpaque"), new XAttribute("Type", relationship.NamespaceName + "/oleObject"),
                new XAttribute("TargetMode", "External"), new XAttribute("Target", "https://example.invalid/linked.docx"))));

            void Edit(string path, Action<XDocument> apply)
            {
                var entry = zip.GetEntry(path)!;
                XDocument xml;
                using (var input = entry.Open()) xml = XDocument.Load(input);
                apply(xml);
                entry.Delete();
                using var output = zip.CreateEntry(path).Open();
                xml.Save(output);
            }
        }

        var original = source.ToArray();
        source.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(source, new WorksOpenOptions("linked-object.docx"));
        Assert.Contains(reopened.Compatibility, item => item.Code == "DOC-LINKED-OBJECT");
        var paragraph = Assert.Single(WordSdk.GetDocument(reopened).Paragraphs);
        Assert.Equal("Local preview", paragraph.Text);
        var preview = Assert.Single(paragraph.Runs, run => run.Picture is not null).Picture!;
        Assert.Equal(asset.Id, preview.AssetId);
        Assert.Equal(45, preview.Width);
        Assert.Equal(28, preview.Height);
        using var unchanged = new MemoryStream();
        await reopened.SaveCopyAsync(unchanged, WorksFormat.Docx);
        Assert.Equal(original, unchanged.ToArray());
    }

    private static (TextDocument Document, TextFigure Figure, SlideChart Chart) CreateChart()
    {
        var chart = new SlideChart(WorksheetChartKind.Column, "Marketing forecast", ["Q1", "Q2", "Q3", "Q4"],
            [new SlideChartSeries("Marketing", [18, 27, 44, 36]), new SlideChartSeries("Plan", [16, 22, 39, 35], "#5D6BA8")],
            ShowDataLabels: true, CategoryAxisTitle: "Quarter", ValueAxisTitle: "Thousands");
        var paragraph = TextParagraph.Create("Forecast for the four quarters.");
        var figure = new TextFigure(paragraph.Id, new TextPictureAnchor(TextPictureHorizontalReference.Page,
            TextPictureVerticalReference.Page, 54, 92, Wrap: TextPictureWrap.InFrontOfText),
            new TextFigureNode(Guid.NewGuid(), TextFigureKind.Chart, new(0, 0, 356, 200), "Quarterly forecast") { Chart = chart });
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(500, 410, 35, 36, 35, 36)) { Figures = [figure] };
        return (document, figure, chart);
    }

    private static MemoryStream Rewind(Stream input)
    {
        using (input)
        {
            var result = new MemoryStream();
            input.CopyTo(result);
            result.Position = 0;
            return result;
        }
    }
}
