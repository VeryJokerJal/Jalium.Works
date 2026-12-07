using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordPageSetupTests
{
    private static readonly PageSetup Paper = new(360, 440, 36, 48, 72, 56);

    [Theory]
    [InlineData(TextPageBinding.Standard, false, 1, 60, 60, 288, 288)]
    [InlineData(TextPageBinding.Standard, true, 1, 36, 36, 264, 264)]
    [InlineData(TextPageBinding.Top, false, 1, 36, 36, 288, 288)]
    [InlineData(TextPageBinding.Mirrored, false, 1, 60, 72, 288, 300)]
    [InlineData(TextPageBinding.Mirrored, false, 2, 72, 60, 300, 288)]
    [InlineData(TextPageBinding.Mirrored, true, 1, 36, 96, 264, 324)]
    public async Task BodyAndHeaderUseLogicalPageGeometry(TextPageBinding binding, bool right, int firstPage,
        double firstLeft, double secondLeft, double firstRight, double secondRight)
    {
        var left = TextParagraph.Create("LEFTMARK");
        var aligned = TextParagraph.Create("RIGHTMARK") with { Alignment = ParagraphAlignment.Right };
        var next = left with { Id = Guid.NewGuid(), Pagination = new(PageBreakBefore: true) };
        var page = Paper with { Gutter = 24, GutterOnRight = right };
        var document = new TextDocument(Guid.NewGuid(), [left, aligned, next, aligned with { Id = Guid.NewGuid() }], page)
        {
            PageBinding = binding, FirstPageNumber = firstPage, HeaderFooter = new(new("HEADMARK"), HeaderDistance: 18)
        };
        var result = await DocumentOutput.RenderPdfAsync(new(0, document), "Page setup");
        using var pdf = PdfDocument.Open(result.Bytes);
        var regular = await DocumentOutput.RenderPdfAsync(new(0, document with { PageBinding = TextPageBinding.Standard,
            Page = Paper }), "Page setup");
        using var reference = PdfDocument.Open(regular.Bytes);
        var original = reference.GetPage(1).GetWords().ToDictionary(word => word.Text);
        double rightOrigin = original["RIGHTMARK"].Letters[0].StartBaseLine.X;
        double standardRight = Paper.Width - Paper.Right;
        Assert.Equal(2, pdf.NumberOfPages);
        AssertPage(1, firstLeft, firstRight);
        AssertPage(2, secondLeft, secondRight);
        var geometry = document.GetFirstPageGeometry();
        Assert.Equal(firstLeft, geometry.Left);
        Assert.Equal(firstRight, geometry.Width - geometry.Right);
        Assert.Equal(binding == TextPageBinding.Top ? 72 : 48, geometry.Top);

        if (binding == TextPageBinding.Top)
        {
            var moved = pdf.GetPage(1).GetWords().ToDictionary(word => word.Text);
            Assert.Equal(original["HEADMARK"].BoundingBox.Top, moved["HEADMARK"].BoundingBox.Top, 2);
            Assert.Equal(24, original["LEFTMARK"].BoundingBox.Top - moved["LEFTMARK"].BoundingBox.Top, 2);
        }

        void AssertPage(int number, double expectedLeft, double expectedRight)
        {
            var words = pdf.GetPage(number).GetWords().ToDictionary(word => word.Text);
            Assert.InRange(words["LEFTMARK"].Letters[0].StartBaseLine.X, expectedLeft - .1, expectedLeft + .1);
            Assert.InRange(words["HEADMARK"].Letters[0].StartBaseLine.X, expectedLeft - .1, expectedLeft + .1);
            double expectedOrigin = rightOrigin + expectedRight - standardRight;
            Assert.InRange(words["RIGHTMARK"].Letters[0].StartBaseLine.X, expectedOrigin - .1, expectedOrigin + .1);
        }
    }

    [Theory]
    [InlineData(TextPageBinding.Mirrored, "mirrorMargins")]
    [InlineData(TextPageBinding.Top, "gutterAtTop")]
    public async Task PageSetupUsesNativeDocxAndRetainsWorksSectionInheritance(TextPageBinding binding, string flag)
    {
        var first = TextParagraph.Create("First");
        var second = TextParagraph.Create("Second");
        var document = new TextDocument(Guid.NewGuid(), [first, second, TextParagraph.Create("Third")], Paper)
        {
            SectionBreaks = [new(first.Id), new(second.Id)]
        };
        await using var session = WordSdk.FromDocument(document);
        var local = Paper with { Gutter = 24, GutterOnRight = true };
        Assert.True(WordSdk.SetPageSetup(session, local, first.Id, binding).Changed);
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package).Select(error => error.Description));
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                var main = ReadPart("document");
                var settings = ReadPart("settings");
                var ns = main.Name.Namespace;
                Assert.Single(settings.Elements(ns + flag));
                Assert.Equal(new[] { "0", "480", "480" }, main.Descendants(ns + "pgMar").Select(margin => (string)margin.Attribute(ns + "gutter")!));
                Assert.Equal(2, main.Descendants(ns + "rtlGutter").Count());

                XElement ReadPart(string name)
                {
                    using var part = archive.GetEntry($"word/{name}.xml")!.Open();
                    return XDocument.Load(part).Root!;
                }
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("binding" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var roundTrip = WordSdk.GetDocument(reopened);
            Assert.Equal(binding, roundTrip.PageBinding);
            Assert.Equal(local, roundTrip.SectionBreaks[0].Page);
            Assert.Null(roundTrip.SectionBreaks[1].Page);
            Assert.Equal(local, roundTrip.GetSectionLayouts()[2].Page);
            Assert.True(WordSdk.SetPageSetup(reopened, null, roundTrip.SectionBreaks[0].AfterParagraphId).Changed);
            Assert.Equal(Paper, WordSdk.GetDocument(reopened).GetSectionLayouts()[2].Page);
        }
    }

    [Fact]
    public async Task BindingAndSectionMarginsValidateTogetherAndUndoTogether()
    {
        var first = TextParagraph.Create("First");
        var page = new PageSetup(200, 250, 40, 40, 40, 40) { Gutter = 50 };
        var document = new TextDocument(Guid.NewGuid(), [first, TextParagraph.Create("Next")], page)
        {
            PageBinding = TextPageBinding.Top,
            SectionBreaks = [new(first.Id)],
            Columns = new(2) { CustomColumns = [new(45, 20), new(45)] }
        };
        await using var session = WordSdk.FromDocument(document);
        long revision = session.GetSnapshot().Revision;
        Assert.Throws<WorksSdkException>(() => WordSdk.SetPageSetup(session, page, binding: TextPageBinding.Mirrored));
        Assert.Throws<WorksSdkException>(() => WordSdk.SetPageSetup(session, page with { Gutter = -1 }));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        var edited = page with { Gutter = 10 };
        Assert.True(WordSdk.SetPageSetup(session, edited, binding: TextPageBinding.Mirrored, expectedRevision: revision).Changed);
        Assert.True(session.Undo());
        Assert.Equal(page, WordSdk.GetDocument(session).Page);
        Assert.Equal(TextPageBinding.Top, WordSdk.GetDocument(session).PageBinding);
        Assert.True(session.Redo());
        var updated = WordSdk.GetDocument(session);
        Assert.Equal(TextPageBinding.Mirrored, updated.PageBinding);
        Assert.Equal(edited, updated.GetSectionLayouts()[1].Page);
    }

    [Fact]
    public async Task MirroredSectionsReserveTheOppositePageBeforeAnOddRestart()
    {
        var first = TextParagraph.Create("FIRST");
        var source = new TextDocument(Guid.NewGuid(), [first, TextParagraph.Create("RESTART")], Paper with { Gutter = 24 })
        {
            PageBinding = TextPageBinding.Mirrored,
            HeaderFooter = new(new("PAGE {PAGE} OF {NUMPAGES}")),
            SectionBreaks = [new(first.Id, PageNumberStart: 7)]
        };
        var result = await DocumentOutput.RenderPdfAsync(new(0, source), "Restart");
        using var pdf = PdfDocument.Open(result.Bytes);
        Assert.Equal(3, pdf.NumberOfPages);
        Assert.Empty(pdf.GetPage(2).Letters);
        Assert.Contains("PAGE 7 OF 3", pdf.GetPage(3).Text);
    }
}
