using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordSectionTests
{
    [Fact]
    public async Task NativeDocxAndWorksKeepSectionBoundariesPropertiesAndInheritedBands()
    {
        var source = CreateDocument();
        await using var session = WordSdk.FromDocument(source);
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                var part = package.MainDocumentPart!;
                var body = part.Document!.Body!;
                var sections = body.Elements<Paragraph>().Select(paragraph => paragraph.ParagraphProperties?.GetFirstChild<SectionProperties>()).OfType<SectionProperties>().ToArray();
                Assert.Equal(4, sections.Length);
                Assert.Equal(3, sections[0].GetFirstChild<PageNumberType>()?.Start?.Value);
                Assert.Equal(SectionMarkValues.Continuous, sections[1].GetFirstChild<SectionType>()?.Val?.Value);
                Assert.Equal(SectionMarkValues.OddPage, sections[2].GetFirstChild<SectionType>()?.Val?.Value);
                Assert.Equal(SectionMarkValues.EvenPage, sections[3].GetFirstChild<SectionType>()?.Val?.Value);
                Assert.Equal(7, sections[2].GetFirstChild<PageNumberType>()?.Start?.Value);
                Assert.Equal(HeaderFooterValues.First, Assert.Single(sections[2].Elements<FooterReference>()).Type?.Value);
                Assert.NotNull(body.GetFirstChild<SectionProperties>());
                Assert.Equal(3, part.HeaderParts.Count());
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("sections" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var actual = WordSdk.GetDocument(reopened);
            Assert.Equal(3, actual.FirstPageNumber);
            Assert.Equal(source.SectionBreaks.Select(section => section.AfterParagraphId), actual.SectionBreaks.Select(section => section.AfterParagraphId));
            Assert.Equal<TextSectionLayout>(source.GetSectionLayouts(), actual.GetSectionLayouts());
        }

        using var text = new MemoryStream();
        Assert.Contains((await session.SaveCopyAsync(text, EngineFormat.Text, allowLoss: true)).Preview.Notices, notice => notice.Code == "EXPORT-TEXT");
    }

    [Fact]
    public async Task PdfAndPngKeepPhysicalPageOrderSizesAndLogicalPageFields()
    {
        await using var session = WordSdk.FromDocument(CreateDocument());
        var snapshot = session.GetSnapshot();
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Section layout");
        Assert.Equal(5, pdf.PageCount);
        var bytes = ImmutableArray.Create(pdf.Bytes);
        Assert.Contains("Opening", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.Contains("Same paper", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.Contains("Page 3 of 5", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.True(string.IsNullOrWhiteSpace(await DocumentOutput.ReadPdfTextAsync(bytes, 2)));
        var spread = await DocumentOutput.ReadPdfTextAsync(bytes, 3);
        Assert.Contains("First in the section", spread);
        Assert.Contains("Page 7 of 5", spread);
        var even = await DocumentOutput.ReadPdfTextAsync(bytes, 4);
        Assert.Contains("Even body", even);
        Assert.DoesNotContain("Running heading", even);
        Assert.Contains("Page 8 of 5", even);
        Assert.Contains("Page 9 of 5", await DocumentOutput.ReadPdfTextAsync(bytes, 5));
        using var pages = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        Assert.Equal(440, pages.GetPage(3).Width);
        Assert.Equal(310, pages.GetPage(3).Height);
        Assert.Equal(310, pages.GetPage(5).Width);

        foreach (var number in new[] { 2, 3 })
        {
            using var png = new MemoryStream();
            var receipt = await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: number, Dpi: 72));
            Assert.Equal(number == 2 ? 310 : 440, receipt.PixelWidth);
            Assert.Equal(number == 2 ? 440 : 310, receipt.PixelHeight);
            Assert.True(png.Length > 300);
        }
    }

    [Fact]
    public void DeletingSectionBoundaryMergesFollowingLayoutAndEditsRemainAtomic()
    {
        var source = CreateDocument();
        var session = DocumentSession.FromDocument(source);
        var second = source.SectionBreaks[1];
        var following = source.GetSectionLayouts()[2];
        Assert.True(session.Execute(new RemoveTextSectionBreak(second.AfterParagraphId)).Changed);
        var merged = Assert.IsType<TextDocument>(session.Snapshot.Document);
        Assert.Equal(3, merged.SectionBreaks.Length);
        Assert.Equal(TextSectionStart.Continuous, merged.SectionBreaks[0].Start);
        Assert.Equal(following with { Start = TextSectionStart.Continuous }, merged.GetSectionLayouts()[1]);
        Assert.True(session.Undo());
        Assert.Equal(source, session.Snapshot.Document);
        Assert.True(session.Redo());
        Assert.Equal(merged, session.Snapshot.Document);
        Assert.True(session.Undo());

        Assert.True(session.Execute(new ReplaceParagraphs(source.Paragraphs.RemoveAt(1))).Changed);
        Assert.Equal<TextSectionBreak>(merged.SectionBreaks, Assert.IsType<TextDocument>(session.Snapshot.Document).SectionBreaks);
        Assert.True(session.Undo());
        long revision = session.Snapshot.Revision;
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetTextSectionBreak(second with { PageNumberStart = -1 })));
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetTextSectionBreak(second with { AfterParagraphId = Guid.NewGuid() })));
        Assert.Equal(revision, session.Snapshot.Revision);
        Assert.Equal(source, session.Snapshot.Document);
    }

    private static TextDocument CreateDocument()
    {
        ImmutableArray<TextParagraph> paragraphs = [TextParagraph.Create("Opening"), TextParagraph.Create("Same paper"),
            TextParagraph.Create("Odd body"), TextParagraph.Create("Even body"), TextParagraph.Create("New paper")];
        var portrait = new PageSetup(310, 440, 35, 48, 35, 48);
        var landscape = new PageSetup(440, 310, 42, 48, 42, 48);
        return new TextDocument(Guid.NewGuid(), paragraphs, portrait)
        {
            FirstPageNumber = 3,
            HeaderFooter = new(Header: new("Running heading"), Footer: new("Page {PAGE} of {NUMPAGES}"),
                EvenFooter: new("Page {PAGE} of {NUMPAGES}"), DifferentEvenPages: true),
            SectionBreaks =
            [
                new(paragraphs[0].Id, TextSectionStart.Continuous),
                new(paragraphs[1].Id, TextSectionStart.OddPage, landscape,
                    new(FirstHeader: new("First in the section"), DifferentFirstPage: true,
                        FirstFooter: new("Page {PAGE} of {NUMPAGES}")), PageNumberStart: 7),
                new(paragraphs[2].Id, TextSectionStart.EvenPage, HeaderFooter: new(EvenHeader: new(""))),
                new(paragraphs[3].Id, Page: portrait)
            ]
        };
    }
}
