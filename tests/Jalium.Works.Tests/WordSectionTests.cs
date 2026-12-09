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
    public async Task EditableFormatsKeepSectionBoundariesPropertiesAndInheritedBands()
    {
        var source = CreateDocument();
        await using var session = WordSdk.FromDocument(source);
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works, EngineFormat.Rtf })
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

    [Fact]
    public async Task UnlinkCopiesOneBandAndRelinkRestoresInheritanceWithoutChangingOtherVariants()
    {
        var source = CreateLinkedDocument();
        await using var session = WordSdk.FromDocument(source);
        var second = source.SectionBreaks[0].AfterParagraphId;
        var third = source.SectionBreaks[1].AfterParagraphId;
        var initial = WordSdk.GetPageBand(session, third, header: true, TextPageVariant.Regular);
        Assert.Equal(new(source.HeaderFooter!.Header, 1, IsLinked: true), initial);
        Assert.True(WordSdk.SetPageBandLink(session, second, header: true, TextPageVariant.Regular, linked: false).Changed);
        Assert.Equal(new(initial.Content, 2, IsLinked: false), WordSdk.GetPageBand(session, second, true, TextPageVariant.Regular));
        Assert.Equal(new(initial.Content, 2, IsLinked: true), WordSdk.GetPageBand(session, third, true, TextPageVariant.Regular));
        Assert.Equal(new(source.HeaderFooter.EvenHeader, 1, IsLinked: true),
            WordSdk.GetPageBand(session, second, true, TextPageVariant.Even));
        Assert.Equal(new(source.HeaderFooter.FirstFooter, 1, IsLinked: true),
            WordSdk.GetPageBand(session, second, false, TextPageVariant.First));
        Assert.False(WordSdk.SetPageBandLink(session, second, true, TextPageVariant.Regular, linked: false).Changed);
        Assert.True(session.Undo());
        Assert.Equal(initial, WordSdk.GetPageBand(session, third, true, TextPageVariant.Regular));
        Assert.True(session.Redo());

        var blank = WordSdk.GetPageBand(session, second, header: false, TextPageVariant.Even);
        Assert.Equal(new(null, null, IsLinked: true), blank);
        Assert.True(WordSdk.SetPageBandLink(session, second, false, TextPageVariant.Even, linked: false).Changed);
        Assert.Equal(new(new RunningPageText("", ParagraphAlignment.Right), 2, IsLinked: false),
            WordSdk.GetPageBand(session, second, false, TextPageVariant.Even));
        var changed = source.HeaderFooter with { EvenFooter = new("Even footer") };
        Apply(session, new SetPageHeaderFooter(changed));
        Assert.Equal("", WordSdk.GetPageBand(session, third, false, TextPageVariant.Even).Content?.Template);
        Assert.True(WordSdk.SetPageBandLink(session, second, false, TextPageVariant.Even, linked: true).Changed);
        Assert.Equal(new(changed.EvenFooter, 1, IsLinked: true), WordSdk.GetPageBand(session, third, false, TextPageVariant.Even));
    }

    [Fact]
    public async Task MultiSectionRunningPageFieldsFollowReflowAndNativeLinksSurviveSaving()
    {
        var source = CreateLinkedDocument();
        await using var session = WordSdk.FromDocument(source);
        var second = source.SectionBreaks[0].AfterParagraphId;
        var third = source.SectionBreaks[1].AfterParagraphId;
        WordSdk.SetPageBandLink(session, second, true, TextPageVariant.Regular, linked: false);
        Apply(session, new SetPageHeaderFooter(source.HeaderFooter! with { Header = new("Revised {PAGE} of {NUMPAGES}") }));
        await CheckPdf(session, "Revised 1 of 5", null, "Opening 7 of 5", "Even 8 of 5", "Report 9 of 5");

        var paragraph = source.Paragraphs[1] with { Runs = [new($"A{TextParagraphPagination.PageBreak}B{TextParagraphPagination.PageBreak}C")] };
        Apply(session, new ReplaceParagraphs(source.Paragraphs.SetItem(1, paragraph)));
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works, EngineFormat.Rtf })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                var sections = package.MainDocumentPart!.Document!.Body!.Descendants<SectionProperties>().ToArray();
                Assert.Equal(3, sections.Length);
                Assert.Equal(HeaderFooterValues.Default, Assert.Single(sections[1].Elements<HeaderReference>()).Type?.Value);
                Assert.Empty(sections[1].Elements<FooterReference>());
                Assert.Empty(sections[2].Elements<HeaderReference>());
                Assert.Equal(7, sections[1].GetFirstChild<PageNumberType>()?.Start?.Value);
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("linked" + DocumentStore.Extension(format)));
            Assert.Equal(new(source.HeaderFooter.Header, 2, IsLinked: true), WordSdk.GetPageBand(reopened, third, true, TextPageVariant.Regular));
            Assert.Equal(new(source.HeaderFooter.FirstHeader, 1, IsLinked: true), WordSdk.GetPageBand(reopened, second, true, TextPageVariant.First));
            await CheckPdf(reopened, "Revised 1 of 6", null, "Opening 7 of 6", "Even 8 of 6", "Report 9 of 6", "Even 10 of 6");
        }

        static async Task CheckPdf(WorksSession session, params string?[] fields)
        {
            var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Linked page bands");
            Assert.Equal(fields.Length, pdf.PageCount);
            var bytes = ImmutableArray.Create(pdf.Bytes);
            for (int page = 1; page <= fields.Length; page++)
            {
                var text = await DocumentOutput.ReadPdfTextAsync(bytes, page);
                if (fields[page - 1] is { } field) Assert.Contains(field, text);
                else Assert.True(string.IsNullOrWhiteSpace(text));
            }
        }
    }

    [Theory]
    [InlineData(1, 8, TextSectionStart.NextPage, 4, 2, 8, 9, false, true)]
    [InlineData(2, 7, TextSectionStart.NextPage, 4, 2, 7, 8, false, true)]
    [InlineData(2, 8, TextSectionStart.NextPage, 5, 3, 8, 9, false, true)]
    [InlineData(1, 8, TextSectionStart.OddPage, 5, 3, 9, 10, false, true)]
    [InlineData(1, 7, TextSectionStart.EvenPage, 4, 2, 8, 9, false, true)]
    [InlineData(2, null, TextSectionStart.OddPage, 4, 2, 3, 4, false, true)]
    [InlineData(2, null, TextSectionStart.EvenPage, 5, 3, 4, 5, false, true)]
    [InlineData(1, 7, TextSectionStart.Continuous, 3, 1, 1, 8, false, true)]
    [InlineData(1, 8, TextSectionStart.Continuous, 3, 1, 1, 8, false, true)]
    [InlineData(2, 7, TextSectionStart.Continuous, 3, 1, 2, 7, true, true)]
    [InlineData(1, 7, TextSectionStart.NextColumn, 3, 1, 1, 2, true, true)]
    [InlineData(1, 7, TextSectionStart.NextColumn, 5, 3, 7, 8, false, true)]
    [InlineData(1, 7, TextSectionStart.NextPage, 4, 2, 7, 8, false, false)]
    [InlineData(1, 8, TextSectionStart.OddPage, 4, 2, 9, 10, false, false)]
    [InlineData(1, null, TextSectionStart.OddPage, 5, 3, 3, 4, false, false)]
    [InlineData(1, 8, TextSectionStart.Continuous, 3, 1, 1, 9, false, false)]
    public async Task WordSectionPageNumbersRespectParityAndSharedPages(int firstNumber, int? restart, TextSectionStart start,
        int pages, int sectionPage, int sectionNumber, int followingNumber, bool twoColumns, bool alternatingPages)
    {
        var source = CreateLinkedDocument();
        var section = source.SectionBreaks[0] with { Start = start, PageNumberStart = restart };
        var document = source with
        {
            FirstPageNumber = firstNumber,
            Columns = twoColumns ? new TextColumnLayout(2) : null,
            HeaderFooter = source.HeaderFooter! with { DifferentEvenPages = alternatingPages },
            SectionBreaks = source.SectionBreaks.SetItem(0, section)
        };
        var pdf = await DocumentOutput.RenderPdfAsync(new DocumentSnapshot(0, document), "Section numbering");
        Assert.Equal(pages, pdf.PageCount);
        var bytes = ImmutableArray.Create(pdf.Bytes);
        var opening = await DocumentOutput.ReadPdfTextAsync(bytes, sectionPage);
        Assert.Contains($"{sectionNumber} of {pages}", opening);
        Assert.Contains("A", opening);
        var following = await DocumentOutput.ReadPdfTextAsync(bytes, sectionPage + 1);
        Assert.Contains($"{followingNumber} of {pages}", following);
        Assert.Contains("B", following);
    }

    private static void Apply(WorksSession session, DocumentEdit edit) =>
        Assert.True(session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "Test", [edit])).Changed);

    private static TextDocument CreateLinkedDocument()
    {
        ImmutableArray<TextParagraph> paragraphs = [TextParagraph.Create("Intro"),
            TextParagraph.Create($"A{TextParagraphPagination.PageBreak}B"), TextParagraph.Create("Afterword")];
        return new TextDocument(Guid.NewGuid(), paragraphs, new PageSetup(310, 440, 42, 52, 42, 52))
        {
            HeaderFooter = new(Header: new("Report {PAGE} of {NUMPAGES}", ParagraphAlignment.Center),
                Footer: new("Shared footer"), FirstHeader: new("Opening {PAGE} of {NUMPAGES}"), FirstFooter: new("Opening footer"),
                EvenHeader: new("Even {PAGE} of {NUMPAGES}", ParagraphAlignment.Right), DifferentEvenPages: true),
            SectionBreaks =
            [
                new(paragraphs[0].Id, HeaderFooter: new(DifferentFirstPage: true), PageNumberStart: 7),
                new(paragraphs[1].Id)
            ]
        };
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
