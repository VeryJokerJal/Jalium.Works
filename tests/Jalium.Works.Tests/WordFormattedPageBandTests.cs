using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordFormattedPageBandTests
{
    [Fact]
    public async Task NamedStylesRunFormattingTabsAndFieldsRemainEditableThroughDocxAndWorks()
    {
        var document = MakeDocument();
        var anchor = document.SectionBreaks[0].AfterParagraphId;
        await using var session = WordSdk.FromDocument(document);
        var header = WordSdk.GetPageBand(session, null, true, TextPageVariant.Regular).Content!;
        Assert.True(WordSdk.SetPageBandLink(session, anchor, true, TextPageVariant.Regular, linked: false).Changed);
        Assert.True(WordSdk.SetPageBand(session, anchor, false, TextPageVariant.Regular, RunningPageText.FromParagraphs([
            new([new(RunningField.Text, "Section total "), new(RunningField.PageCount) { Format = new(Bold: true) }],
                ParagraphAlignment.Right)
        ])).Changed);
        Assert.True(session.Undo());
        Assert.True(session.Redo());

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == Format.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                var first = package.MainDocumentPart!.HeaderParts.First().Header!;
                Assert.Equal(2, first.Elements<Paragraph>().Count());
                Assert.Contains(first.Descendants<ParagraphStyleId>(), item => item.Val?.Value == "ReportBand");
                Assert.Contains(first.Descendants<TabStop>(), item => item.Val?.Value == TabStopValues.Right);
                Assert.Equal(2, first.Descendants<SimpleField>().Count());
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new("report" + DocumentStore.Extension(format)));
            var saved = WordSdk.GetPageBand(reopened, anchor, true, TextPageVariant.Regular);
            Assert.False(saved.IsLinked);
            Assert.Equal(2, saved.SourceSectionNumber);
            Assert.Equal(header.Template, saved.Content!.Template);
            Assert.Equal("ReportBand", saved.Content.FormattedParagraphs[0].StyleId);
            Assert.Equal("#1E5872", saved.Content.FormattedParagraphs[0].Parts[0].Format!.Color);
            Assert.True(saved.Content.FormattedParagraphs[0].Parts[0].Format!.Bold);
            Assert.True(saved.Content.FormattedParagraphs[0].Parts[1].Format!.Italic);
            Assert.Equal(new TextTabStop(220, TextTabAlignment.Right),
                Assert.Single(saved.Content.FormattedParagraphs[1].Layout!.Tabs));
            Assert.Contains(saved.Content.FormattedParagraphs[1].Parts, part => part.Kind == RunningField.PageCount && part.Format?.Underline == true);
            var footer = WordSdk.GetPageBand(reopened, anchor, false, TextPageVariant.Regular).Content!;
            Assert.Equal("Section total 2", footer.Resolve(2, 2));
            Assert.DoesNotContain(reopened.Compatibility, item => item.Code == "DOC-RUNNING-CONTENT");
        }
    }

    [Fact]
    public async Task TallBandReflowsBodyAndFixedSurfaceUsesItsActualDynamicFields()
    {
        await using var session = WordSdk.FromDocument(MakeDocument());
        var snapshot = session.GetSnapshot();
        var output = await DocumentOutput.RenderPdfAsync(snapshot, "Formatted page bands");
        Assert.Equal(2, output.PageCount);
        var pdfBytes = ImmutableArray.Create(output.Bytes);
        Assert.Contains("Page 1 of 2", await DocumentOutput.ReadPdfTextAsync(pdfBytes, 1));
        Assert.Contains("Page 2 of 2", await DocumentOutput.ReadPdfTextAsync(pdfBytes, 2));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(output.Bytes);
        foreach (int index in new[] { 1, 2 })
        {
            var words = pdf.GetPage(index).GetWords().ToArray();
            var heading = Assert.Single(words, word => word.Text == "Quarterly");
            var page = Assert.Single(words, word => word.Text == "Page");
            var body = Assert.Single(words, word => word.Text == "Content");
            Assert.True(heading.BoundingBox.Bottom > page.BoundingBox.Top);
            Assert.True(page.BoundingBox.Bottom >= body.BoundingBox.Top);
            Assert.InRange(page.BoundingBox.Left, 160, 240);
        }
        using var png = new MemoryStream();
        var receipt = await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 2, Dpi: 72));
        Assert.Equal(320, receipt.PixelWidth);
        Assert.True(png.Length > 400);
    }

    [Theory]
    [InlineData(Format.Odt)]
    [InlineData(Format.Rtf)]
    public async Task PortableFormatsRetainEditableBandParagraphsStylesAndLiveFields(Format format)
    {
        var source = MakeDocument();
        var header = source.HeaderFooter!.Header!.FormattedParagraphs;
        var accent = header[0].Parts[0] with
        {
            Format = header[0].Parts[0].Format! with { Font = "Band Typeface", CharacterStyleId = "BandAccent" }
        };
        var next = header[1] with { Layout = new() { Tabs = [new(220, TextTabAlignment.Right, TextTabLeader.Dot)] } };
        var band = RunningPageText.FromParagraphs([
            header[0] with { Parts = [accent, header[0].Parts[1] with { Literal = "review\n{PAGE}" }] },
            new([]),
            next
        ]);
        var sourceText = source with
        {
            SectionBreaks = [],
            Paragraphs =
            [
                source.Paragraphs[0],
                source.Paragraphs[1] with { Pagination = new(PageBreakBefore: true) },
                TextParagraph.Create("Content three") with { Pagination = new(PageBreakBefore: true) }
            ],
            Styles = source.Styles! with { CharacterStyles = [new("BandAccent", "Band Accent", Properties: new(Underline: true))] },
            HeaderFooter = source.HeaderFooter with
            {
                Header = band, EvenHeader = band, DifferentEvenPages = true, DifferentFirstPage = true,
                FirstFooter = new("First footer")
            }
        };

        await using var session = WordSdk.FromDocument(sourceText);
        Assert.False(session.PreviewSave(format).RequiresConfirmation);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format == Format.Odt)
        {
            using var package = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            using var entry = package.GetEntry("styles.xml")!.Open();
            var styles = XElement.Load(entry);
            XNamespace style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
            XNamespace text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
            var masters = styles.Descendants(style + "master-page").ToArray();
            var opening = Assert.Single(masters, item => item.Attribute(style + "next-style-name") is not null);
            Assert.Null(opening.Element(style + "header"));
            var openingFooter = opening.Element(style + "footer")!;
            Assert.Equal("Firstfooter", openingFooter.Value);
            Assert.Single(openingFooter.Descendants(text + "s"));
            var continuing = Assert.Single(masters, item => (string?)item.Attribute(style + "name") ==
                (string?)opening.Attribute(style + "next-style-name"));
            var native = continuing.Element(style + "header")!;
            Assert.Equal(3, native.Elements(text + "p").Count());
            Assert.Contains(native.Descendants(text + "span"), span => span.Element(text + "page-count") is not null);
        }
        else
        {
            string rtf = Encoding.ASCII.GetString(stream.ToArray());
            Assert.Contains("Band Typeface;", rtf, StringComparison.Ordinal);
            Assert.Contains(@"\tqr \tldot \tx4400", rtf, StringComparison.Ordinal);
            Assert.Contains(@"{\*\fldinst NUMPAGES}{\fldrslt {\ul 1}}", rtf, StringComparison.Ordinal);
        }

        stream.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(stream, new("report" + DocumentStore.Extension(format)));
        var imported = WordSdk.GetDocument(reopened);
        Assert.NotNull(imported.HeaderFooter);
        Assert.True(imported.HeaderFooter.DifferentFirstPage);
        Assert.True(imported.HeaderFooter.DifferentEvenPages);
        Assert.Null(imported.HeaderFooter.ForPage(true, 1));
        Assert.Equal("First footer", imported.HeaderFooter.ForPage(false, 1)!.Template);
        Assert.Equal(band.Template, imported.HeaderFooter.ForPage(true, 2)!.Template);
        var paragraphs = imported.HeaderFooter.Header!.FormattedParagraphs;
        Assert.Equal(3, paragraphs.Length);
        Assert.Empty(paragraphs[1].Parts);
        var styleSheet = imported.Styles!;
        Assert.Contains(styleSheet.ParagraphStyles, style => style.Id == paragraphs[0].StyleId && style.Name == "Report Band");
        Assert.Equal(7, paragraphs[0].Layout!.SpaceAfter);
        var direct = paragraphs[0].Parts[0].Format!;
        Assert.Equal("Band Typeface", direct.Font);
        Assert.Equal("#1E5872", direct.Color);
        Assert.Equal(20, direct.PointSize);
        Assert.True(direct.Bold);
        Assert.Contains(styleSheet.CharacterStyles, style => style.Id == direct.CharacterStyleId && style.Name == "Band Accent");
        Assert.Equal("review\n{PAGE}", paragraphs[0].Parts[1].Literal);
        Assert.True(paragraphs[0].Parts[1].Format!.Italic);
        Assert.Equal(new TextTabStop(220, TextTabAlignment.Right, TextTabLeader.Dot), Assert.Single(paragraphs[2].Layout!.Tabs));
        Assert.Contains(paragraphs[2].Parts, part => part.Kind == RunningField.PageNumber && part.Format?.Bold == true);
        Assert.Contains(paragraphs[2].Parts, part => part.Kind == RunningField.PageCount && part.Format?.Underline == true);
        Assert.DoesNotContain(reopened.Compatibility, item => item.Code is "ODT-PAGE-BAND" or "RTF-BAND" or "RTF-BAND-FIELD");

        var pdf = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "Native page bands");
        Assert.Equal(3, pdf.PageCount);
        Assert.Contains("First footer", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
        Assert.Contains("Page 2 of 3", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 2));
        Assert.Contains("Page 3 of 3", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 3));

        using var docx = new MemoryStream();
        await reopened.SaveCopyAsync(docx, Format.Docx);
        docx.Position = 0;
        using var word = WordprocessingDocument.Open(docx, false);
        Assert.Empty(new OpenXmlValidator().Validate(word));
        Assert.Contains(word.MainDocumentPart!.HeaderParts, part => part.Header!.Descendants<SimpleField>().Count() == 2);
    }

    [Fact]
    public async Task NativeRtfBandsKeepUnicodeParagraphsAndDisplayResultsOfLockedAndUnsupportedFields()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("""
            {\rtf1\ansi\uc1
            {\header\pard\qc {\b \u20013?\u25991?}\tab{\ul\chpgn}\line next\par
            \pard\qr {\field{\*\fldinst PAGEREF local}{\fldrslt {\i 9}}} / {\field\fldlock{\*\fldinst NUMPAGES}{\fldrslt 12}}}
            \pard Body\par}
            """));
        await using var session = await WordSdk.OpenAsync(stream, new("native.rtf"));
        var document = WordSdk.GetDocument(session);
        Assert.Equal("Body", Assert.Single(document.Paragraphs).Text);
        var band = document.HeaderFooter!.Header!;
        Assert.Equal("中文\t3\nnext\n9 / 12", band.Resolve(3, 5));
        Assert.Equal(2, band.FormattedParagraphs.Length);
        Assert.Equal(ParagraphAlignment.Center, band.FormattedParagraphs[0].Alignment);
        Assert.Equal(ParagraphAlignment.Right, band.FormattedParagraphs[1].Alignment);
        Assert.Contains(band.FormattedParagraphs[0].Parts, part => part.Kind == RunningField.PageNumber && part.Format?.Underline == true);
        Assert.Contains(band.FormattedParagraphs[1].Parts, part => part.Literal == "9" && part.Format?.Italic == true);
        Assert.Contains(session.Compatibility, notice => notice.Code == "RTF-BAND-FIELD");
    }

    [Fact]
    public async Task ReplacingOccurrencesKeepsUnrelatedRunStylesParagraphLayoutAndFields()
    {
        await using var session = WordSdk.FromDocument(MakeDocument());
        var original = WordSdk.GetPageBand(session, null, true, TextPageVariant.Regular).Content!;
        var preview = WordSdk.PreviewReplace(session, new("Quarterly"), "Annual");
        Assert.True(WordSdk.ApplyReplace(session, preview).Changed);
        var header = WordSdk.GetPageBand(session, null, true, TextPageVariant.Regular).Content!;
        var first = header.FormattedParagraphs[0];
        Assert.Equal("Annual ", first.Parts[0].Literal);
        Assert.True(first.Parts[0].Format!.Bold);
        Assert.True(first.Parts[1].Format!.Italic);
        Assert.Equal("ReportBand", first.StyleId);
        Assert.Equal(original.FormattedParagraphs[1].Layout, header.FormattedParagraphs[1].Layout);
        Assert.Equal("Annual review\nPlanning\tPage 2 of 4", header.Resolve(2, 4));
        Assert.True(session.Undo());
        Assert.Same(original, WordSdk.GetPageBand(session, null, true, TextPageVariant.Regular).Content);
    }

    private static TextDocument MakeDocument()
    {
        var first = TextParagraph.Create("Content one");
        var header = RunningPageText.FromParagraphs([
            new([
                new(RunningField.Text, "Quarterly ") { Format = new(PointSize: 20, Color: "#1E5872", Bold: true) },
                new(RunningField.Text, "review") { Format = new(PointSize: 20, Italic: true) }
            ], StyleId: "ReportBand", Layout: new(SpaceAfter: 7)),
            new([
                new(RunningField.Text, "Planning\tPage "),
                new(RunningField.PageNumber) { Format = new(Bold: true) },
                new(RunningField.Text, " of "),
                new(RunningField.PageCount) { Format = new(Underline: true) }
            ], Layout: new() { Tabs = [new(220, TextTabAlignment.Right)] })
        ]);
        return new(Guid.NewGuid(), [first, TextParagraph.Create("Content two")], new(320, 280, 36, 32, 36, 36))
        {
            Styles = new([new("ReportBand", "Report Band", Properties: new(Color: "#324958"))]),
            HeaderFooter = new(Header: header, HeaderDistance: 18),
            SectionBreaks = [new(first.Id, TextSectionStart.NextPage)]
        };
    }
}
