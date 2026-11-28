using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordParagraphLayoutTests
{
    [Fact]
    public async Task NativeFormatsPreserveDirectLayoutStyleInheritanceAndTabClears()
    {
        var baseTab = new TextTabStop(72, TextTabAlignment.Center);
        var subsectionTab = new TextTabStop(164, TextTabAlignment.Right, TextTabLeader.Hyphen);
        var paragraph = TextParagraph.Create("Price\t120.25") with { StyleId = "Price" };
        var cellText = TextParagraph.Create("Rate\tValue");
        var table = new TextTable(Guid.NewGuid(), paragraph.Id, [220],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [cellText])])]);
        var document = Document(paragraph) with
        {
            Styles = new([new("Normal", "Normal", Properties: new() { ParagraphLayout = new() { Tabs = [baseTab] } }),
                new("Price", "Price", "Normal", new(SpaceBefore: 9) { ParagraphLayout = new(RightIndent: 12) { Tabs = [subsectionTab] } })], "Normal"),
            Tables = [table]
        };
        var decimalTab = new TextTabStop(120, TextTabAlignment.Decimal, TextTabLeader.Dot);
        var clearTab = new TextTabStop(72, TextTabAlignment.Clear);
        var direct = new TextParagraphLayout(LeftIndent: 30, FirstLineIndent: -12, SpaceAfter: 7,
            LineSpacing: new(TextLineSpacingRule.Exact, 23)) { Tabs = [clearTab, decimalTab] };
        await using var session = WordSdk.FromDocument(document);
        Assert.True(WordSdk.SetParagraphLayout(session, paragraph.Id, direct, ParagraphAlignment.Left).Changed);
        Assert.True(WordSdk.SetParagraphLayout(session, cellText.Id, new(LeftIndent: 11, LineSpacing: new(TextLineSpacingRule.AtLeast, 20))).Changed);
        Assert.True(WordSdk.SetDefaultTabWidth(session, 30).Changed);
        Assert.True(session.Undo());
        Assert.Null(WordSdk.GetDocument(session).DefaultTabWidth);
        Assert.True(session.Redo());

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                stream.Position = 0;
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var body = zip.GetEntry("word/document.xml")!.Open();
                var xml = XDocument.Load(body);
                var ns = xml.Root!.Name.Namespace;
                var space = xml.Descendants(ns + "spacing").First();
                Assert.Equal("460", (string?)space.Attribute(ns + "line"));
                Assert.Equal("exact", (string?)space.Attribute(ns + "lineRule"));
                Assert.Equal("240", (string?)xml.Descendants(ns + "ind").First().Attribute(ns + "hanging"));
                Assert.Equal(new[] { "clear", "decimal" }, xml.Descendants(ns + "tab").Where(tab => tab.Parent?.Name == ns + "tabs")
                    .Select(tab => (string?)tab.Attribute(ns + "val")));
            }
            stream.Position = 0;
            await using var opened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("paragraphs" + DocumentStore.Extension(format)));
            Assert.Empty(opened.Compatibility);
            var loaded = WordSdk.GetDocument(opened);
            var bodyModel = Assert.Single(loaded.Paragraphs);
            var cell = Assert.Single(loaded.Tables[0].Rows[0].Cells[0].Paragraphs);
            Assert.Equal(30, loaded.DefaultTabWidth);
            Assert.True(bodyModel.ExplicitAlignment);
            Assert.Equal(direct.LineSpacing, bodyModel.Layout?.LineSpacing);
            Assert.Equal(-12, bodyModel.Layout?.FirstLineIndent);
            Assert.Equal("Price\t120.25", bodyModel.Text);
            var effective = WordSdk.GetEffectiveParagraphLayout(opened, bodyModel.Id);
            Assert.Equal(12, effective.RightIndent);
            Assert.Equal(9, effective.SpaceBefore);
            Assert.Equal(new[] { clearTab, decimalTab, subsectionTab }, effective.Tabs.AsEnumerable());
            Assert.Equal(11, WordSdk.GetEffectiveParagraphLayout(opened, cell.Id).LeftIndent);
        }
    }

    [Fact]
    public async Task HangingIndentAndExactLeadingPositionEachLine()
    {
        var body = TextParagraph.Create("LINE\nLINE") with
        {
            Layout = new(LeftIndent: 46, RightIndent: 24, FirstLineIndent: -14, SpaceBefore: 0, SpaceAfter: 13,
                LineSpacing: new(TextLineSpacingRule.Exact, 28))
        };
        var next = TextParagraph.Create("LINE") with
        {
            Layout = new(LeftIndent: 0, SpaceBefore: 20, SpaceAfter: 0, LineSpacing: new(TextLineSpacingRule.Exact, 28))
        };
        await using var session = WordSdk.FromDocument(Document(body, next));
        var output = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Measured paragraphs");
        using var pdf = PdfDocument.Open(output.Bytes);
        var lines = pdf.GetPage(1).GetWords().Where(word => word.Text == "LINE").ToArray();
        Assert.Equal(3, lines.Length);
        Assert.InRange(lines[0].BoundingBox.Left, 67.5, 69);
        Assert.InRange(lines[1].BoundingBox.Left, 81.5, 83);
        Assert.InRange(lines[2].BoundingBox.Left, 35.5, 37);
        Assert.InRange(lines[0].BoundingBox.Bottom - lines[1].BoundingBox.Bottom, 27.7, 28.3);
        Assert.InRange(lines[1].BoundingBox.Bottom - lines[2].BoundingBox.Bottom, 47.7, 48.3);
    }

    [Fact]
    public async Task DecimalStopsUseShapedFieldWidthsAndLeadersStayOutOfTheExtractedText()
    {
        var paragraph = TextParagraph.Create("Cost\t2.70\nRevised cost\t120.11") with
        {
            Layout = new() { Tabs = [new(120, TextTabAlignment.Decimal, TextTabLeader.Dot), new(220, TextTabAlignment.Bar)] }
        };
        var automatic = TextParagraph.Create("Key\tVALUE");
        await using var session = WordSdk.FromDocument(Document(paragraph, automatic) with { DefaultTabWidth = 42 });
        var output = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Measured tabs");
        using var pdf = PdfDocument.Open(output.Bytes);
        var first = pdf.GetPage(1);
        var dots = first.Letters.Where(letter => letter.Value == ".").ToArray();
        Assert.Equal(2, dots.Length);
        Assert.All(dots, dot => Assert.InRange(dot.StartBaseLine.X, 155.5, 156.5));
        var value = Assert.Single(first.GetWords(), word => word.Text == "VALUE");
        Assert.InRange(value.BoundingBox.Left, 77.5, 79);

        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 72));
        using var pixels = SKBitmap.Decode(png.ToArray());
        int baseline = (int)Math.Round(first.Height - dots[0].StartBaseLine.Y);
        Assert.Contains(Enumerable.Range(85, 43), x =>
            Enumerable.Range(baseline - 4, 7).Any(y => pixels.GetPixel(x, y).Red < 220));
        Assert.Contains(Enumerable.Range(baseline - 9, 11), y =>
            Enumerable.Range(255, 3).Any(x => pixels.GetPixel(x, y).Red < 225));
    }

    private static TextDocument Document(params TextParagraph[] paragraphs) => new(Guid.NewGuid(),
        [.. paragraphs], new(360, 280, 36, 36, 36, 36));
}
