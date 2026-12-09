using System.Collections.Immutable;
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
