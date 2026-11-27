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

namespace Jalium.Works.Tests;

public sealed class WordColumnTests
{
    [Fact]
    public async Task NativeFormatsKeepCustomColumnGeometryAndInlineBreaks()
    {
        var intro = TextParagraph.Create("Introduction");
        var body = TextParagraph.Create("Alpha Bravo");
        var document = new TextDocument(Guid.NewGuid(), [intro, body], new PageSetup(360, 300, 30, 30, 30, 30))
        {
            SectionBreaks = [new(intro.Id, TextSectionStart.NextColumn)]
        };
        await using var session = WordSdk.FromDocument(document);
        var custom = new TextColumnLayout(2, Separator: true) { CustomColumns = [new(185, 20), new(95)] };
        Assert.True(WordSdk.SetSectionColumns(session, new(2, 24)).Changed);
        Assert.True(WordSdk.SetSectionColumns(session, custom, intro.Id).Changed);
        Assert.True(WordSdk.InsertColumnBreak(session, body.Id, 6).Changed);
        long revision = session.GetSnapshot().Revision;
        Assert.IsType<InvalidDataException>(Assert.Throws<WorksSdkException>(() => WordSdk.SetSectionColumns(session, new(3, 180))).InnerException);
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.True(session.Undo());
        Assert.Equal("Alpha Bravo", WordSdk.GetDocument(session).Paragraphs[1].Text);
        Assert.True(session.Redo());

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var xml = archive.GetEntry("word/document.xml")!.Open();
                var root = XDocument.Load(xml).Root!;
                var ns = root.Name.Namespace;
                var columnElements = root.Descendants(ns + "cols").ToArray();
                Assert.Equal("480", (string?)columnElements[0].Attribute(ns + "space"));
                Assert.Equal("0", (string?)columnElements[1].Attribute(ns + "equalWidth"));
                Assert.Equal(new[] { "3700", "1900" }, columnElements[1].Elements(ns + "col").Select(column => (string?)column.Attribute(ns + "w")));
                Assert.Equal("column", (string?)Assert.Single(root.Descendants(ns + "br")).Attribute(ns + "type"));
                Assert.Equal("nextColumn", (string?)Assert.Single(root.Descendants(ns + "type")).Attribute(ns + "val"));
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("columns" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var actual = WordSdk.GetDocument(reopened);
            Assert.Equal("Alpha \fBravo", actual.Paragraphs[1].Text);
            Assert.Equal(new TextColumnLayout(2, 24), actual.GetSectionLayouts()[0].Columns);
            Assert.Equal(custom.CustomColumns, actual.GetSectionLayouts()[1].Columns.CustomColumns.AsEnumerable());
            Assert.True(actual.GetSectionLayouts()[1].Columns.Separator);
        }
    }

    [Fact]
    public async Task FixedPagesFlowAcrossUnequalColumnsAndContinuousSectionBoundaries()
    {
        var intro = TextParagraph.Create("INTRO");
        var span = TextParagraph.Create("LEFT\fRIGHT");
        var after = TextParagraph.Create("CONCLUSION");
        var document = new TextDocument(Guid.NewGuid(), [intro, span, after], new PageSetup(360, 300, 30, 30, 30, 30))
        {
            HeaderFooter = new(Footer: new("PAGE {PAGE} OF {NUMPAGES}")),
            SectionBreaks =
            [
                new(intro.Id, TextSectionStart.Continuous)
                {
                    Columns = new TextColumnLayout(2, Separator: true) { CustomColumns = [new(185, 20), new(95)] }
                },
                new(span.Id, TextSectionStart.Continuous) { Columns = new() }
            ]
        };
        await using var session = WordSdk.FromDocument(document);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Columns");
        Assert.Equal(1, pdf.PageCount);
        using var pages = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        var words = pages.GetPage(1).GetWords().Where(word => word.Text is "LEFT" or "RIGHT" or "INTRO" or "CONCLUSION")
            .ToDictionary(word => word.Text, StringComparer.Ordinal);
        var left = words["LEFT"].BoundingBox;
        var right = words["RIGHT"].BoundingBox;
        Assert.InRange(left.Left, 28, 32);
        Assert.InRange(right.Left, 233, 237);
        Assert.InRange(right.Bottom - left.Bottom, -.2, .2);
        Assert.True(words["INTRO"].BoundingBox.Bottom > left.Bottom);
        Assert.True(words["CONCLUSION"].BoundingBox.Bottom < left.Bottom);

        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 72));
        using var pixels = SKBitmap.Decode(png.ToArray());
        Assert.Equal(360, pixels.Width);
        Assert.Equal(300, pixels.Height);
        Assert.Contains(Enumerable.Range(49, 9), y => pixels.GetPixel(225, y).Red < 225);
    }

    [Fact]
    public async Task AutomaticOverflowAndExplicitLastColumnBreakAdvanceToNextPage()
    {
        var paragraphs = Enumerable.Range(0, 7).Select(index => TextParagraph.Create($"ROW{index:D2}")).ToList();
        paragraphs.Add(TextParagraph.Create("BEFORE\fAFTER"));
        var document = new TextDocument(Guid.NewGuid(), [.. paragraphs], new PageSetup(280, 155, 24, 24, 24, 24))
        {
            Columns = new(2, 15)
        };
        await using var session = WordSdk.FromDocument(document);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Column overflow");
        Assert.Equal(2, pdf.PageCount);
        using var pages = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        var first = pages.GetPage(1).GetWords().ToDictionary(word => word.Text, StringComparer.Ordinal);
        Assert.InRange(first["ROW00"].BoundingBox.Left, 23, 26);
        Assert.True(first.TryGetValue("BEFORE", out var before), $"Page 1 contains {string.Join(", ", first.Keys)}. " +
            $"Page 2 contains {string.Join(", ", pages.GetPage(2).GetWords().Select(word => word.Text))}.");
        Assert.True(before.BoundingBox.Left > 130);
        var second = Assert.Single(pages.GetPage(2).GetWords());
        Assert.Equal("AFTER", second.Text);
        Assert.InRange(second.BoundingBox.Left, 23, 26);
    }

    [Fact]
    public async Task UnequalColumnOverflowRewrapsRemainingWordsInSourceOrder()
    {
        var terms = Enumerable.Range(0, 36).Select(index => $"WORD{index:D2}").ToArray();
        var body = TextParagraph.Create(string.Join(' ', terms));
        var document = new TextDocument(Guid.NewGuid(), [body], new PageSetup(340, 145, 28, 24, 28, 24))
        {
            Columns = new TextColumnLayout(2) { CustomColumns = [new(175, 18), new(91)] }
        };
        await using var session = WordSdk.FromDocument(document);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Unequal overflow");
        using var pages = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        var first = pages.GetPage(1).GetWords().ToArray();
        Assert.Contains(first, word => word.BoundingBox.Left > 220);
        Assert.All(first, word => Assert.True(word.BoundingBox.Right <= (word.BoundingBox.Left > 220 ? 313 : 204)));
        var all = pages.GetPages().SelectMany(page => page.Letters).Select(letter => letter.Value);
        Assert.Equal(string.Concat(terms), string.Concat(all).Replace(" ", "", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ColumnRelativeAnchorFollowsTheSectionStartingInTheNextColumn()
    {
        using var surface = SKSurface.Create(new SKImageInfo(20, 12));
        surface.Canvas.Clear(new SKColor(51, 101, 87));
        using var pictureImage = surface.Snapshot();
        using var png = pictureImage.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(png.ToArray());
        var picture = new TextPicture(Guid.NewGuid(), asset.Id, 40, 24)
        {
            Anchor = new(HorizontalAlignment: TextPictureAlignment.End, Wrap: TextPictureWrap.Square, DistanceLeft: 7)
        };
        var first = TextParagraph.Create("OPENING");
        var second = new TextParagraph(Guid.NewGuid(), [TextRun.FromPicture(picture), new TextRun("RIGHT COLUMN BODY")]);
        var document = new TextDocument(Guid.NewGuid(), [first, second], new PageSetup(340, 250, 28, 24, 28, 24))
        {
            Assets = System.Collections.Immutable.ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset),
            Columns = new(2, 24),
            SectionBreaks = [new(first.Id, TextSectionStart.NextColumn)]
        };
        await using var session = WordSdk.FromDocument(document);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Column anchor");
        Assert.Equal(1, pdf.PageCount);
        using var pages = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        var page = pages.GetPage(1);
        var image = Assert.Single(page.GetImages()).BoundingBox;
        Assert.InRange(image.Left, 271, 273);
        Assert.InRange(image.Right, 311, 313);
        var right = Assert.Single(page.GetWords(), word => word.Text == "RIGHT").BoundingBox;
        Assert.InRange(right.Left, 181, 184);
        Assert.True(right.Right <= image.Left - 7);
    }
}
