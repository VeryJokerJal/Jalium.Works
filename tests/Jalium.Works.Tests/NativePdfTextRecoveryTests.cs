using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;

namespace Jalium.Works.Tests;

public sealed class NativePdfTextRecoveryTests
{
    [Fact]
    public async Task RecoversActualWordPdfGeometryFormattingAndBlankPagesWithEquivalentEvidence()
    {
        var pdf = await CreateWordPdf();
        byte[] bytes = pdf.Bytes.ToArray();
        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 0, null, null, default, out _));
        var expected = LegacyPdfOracle.Recover(bytes, 0, null, null, null, default);
        var progress = new RecordedProgress();
        await using var input = PdfSdk.FromDocument(pdf);
        var actual = await PdfSdk.RecoverTextAsync(input, progress: progress);
        Assert.Equal(new[] { 1, 2, 3 }, progress.Pages);
        AssertRecoveryEqual(expected, actual);
        Assert.Equal(PdfTextRecoveryOrder.NoText, actual.Pages[1].ReadingOrder);
        Assert.All(actual.Pages, page => Assert.True(page.OmittedPaths > 0));
        var document = Assert.IsType<TextDocument>(actual.Document);
        Assert.Equal("Café draft, ready.", document.Paragraphs[0].Text);
        Assert.Equal("Appendix evidence", document.Paragraphs[2].Text);
        Assert.True(document.Paragraphs[2].Runs[0].Format.Bold);
        Assert.Equal(276, document.GetSectionLayouts()[2].Page.Width);
        var blankOnly = await PdfSdk.RecoverTextAsync(input, new(2, 2));
        Assert.Null(blankOnly.Document);
        Assert.Equal(2, Assert.Single(blankOnly.Pages).PageNumber);
    }

    [Fact]
    public async Task AmbiguousLaterPageUsesTheFullReaderWithoutChangingSupportedPageRanges()
    {
        var pdf = await CreateWordPdf(includeSecondLine: true);
        var bytes = pdf.Bytes.ToArray();
        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 8, new(1, 2), null, default, out _));
        Assert.False(DocumentOutput.TryRecoverNativePdf(bytes, 8, null, null, default, out var declined));
        Assert.Null(declined);
        var expected = LegacyPdfOracle.Recover(bytes, 8, null, null, null, default);
        var progress = new RecordedProgress();
        var actual = await DocumentOutput.RecoverPdfTextAsync(new(8, pdf), progress: progress);
        Assert.Equal(new[] { 1, 2, 3 }, progress.Pages);
        AssertRecoveryEqual(expected, actual);
    }

    [Fact]
    public async Task WordProseRecoversWrappedStyledParagraphsAndSeparatedHeadingsAcrossPages()
    {
        var pdf = await CreateProsePdf();
        byte[] bytes = pdf.Bytes.ToArray();
        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 5, null, null, default, out _));
        var expected = LegacyPdfOracle.Recover(bytes, 5, null, null, null, default);
        var progress = new RecordedProgress();
        var actual = await DocumentOutput.RecoverPdfTextAsync(new(5, pdf), progress: progress);
        Assert.Equal(new[] { 1, 2, 3 }, progress.Pages);
        AssertRecoveryEqual(expected, actual);
        var document = Assert.IsType<TextDocument>(actual.Document);
        Assert.Equal("Quarterly review", document.Paragraphs[0].Text);
        Assert.Equal(ParagraphRole.Heading, document.Paragraphs[0].Role);
        Assert.Contains(document.Paragraphs, paragraph => paragraph.Text.Contains("approved work", StringComparison.Ordinal) &&
            paragraph.Text.Contains("reporting period", StringComparison.Ordinal) &&
            paragraph.Runs.Any(run => run.Format.Bold) && paragraph.Runs.Any(run =>
                OperatingSystem.IsWindows() ? run.Format.Italic : run.Format.PointSize == 13));
        Assert.Contains(document.Paragraphs, paragraph => paragraph.Text == "Next steps");
        var range = new PdfTextRecoveryOptions(2, 3);
        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 5, range, null, default, out var selected));
        Assert.Equal(new[] { 2, 3 }, selected.Pages.Select(page => page.PageNumber));
        AssertRecoveryEqual(LegacyPdfOracle.Recover(bytes, 5, range, null, null, default), selected);
    }

    [Fact]
    public async Task RecoversLatinStandardFontsWithMatchingWordFormatting()
    {
        byte[] bytes = StandardType1Document();
        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 5, null, null, default, out var standalone));
        var expected = LegacyPdfOracle.Recover(bytes, 5, null, null, null, default);
        AssertRecoveryEqual(expected, standalone);

        var input = new PdfDocument(Guid.NewGuid(), [.. bytes]);
        var actual = await DocumentOutput.RecoverPdfTextAsync(new(5, input));
        AssertRecoveryEqual(expected, actual);
        Assert.All(actual.Pages, page => Assert.Equal(PdfTextRecoveryOrder.Geometric, page.ReadingOrder));
        var document = Assert.IsType<TextDocument>(actual.Document);
        Assert.Equal(new[] { "Corpus shipping ledger", "Final review", "Final packing list" },
            document.Paragraphs.Select(paragraph => paragraph.Text));
        var standard = Assert.Single(document.Paragraphs[0].Runs).Format;
        Assert.Equal(18, standard.PointSize);
        Assert.False(standard.Bold);
        Assert.False(standard.Italic);
        var emphasized = Assert.Single(document.Paragraphs[1].Runs).Format;
        Assert.Equal(20, emphasized.PointSize);
        Assert.True(emphasized.Bold);
        Assert.True(emphasized.Italic);
        Assert.Equal(1, actual.Pages[1].OmittedPaths);
    }

    [Theory]
    [InlineData("Symbol", "Χ")]
    [InlineData("ZapfDingbats", "✣")]
    public async Task RecoversUnembeddedStandardSymbolsInContentOrder(string font, string firstGlyph)
    {
        byte[] bytes = StandardType1Document(font);
        Assert.False(DocumentOutput.TryRecoverNativePdf(bytes, 0, null, null, default, out _));
        string expected = await LegacyPdfOracle.ReadAsync([.. bytes], 1, default);
        Assert.StartsWith(firstGlyph, expected);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        var copy = await DocumentOutput.RecoverPdfTextAsync(new(0, new PdfDocument(Guid.NewGuid(), [.. bytes])), new(1, 1));
        Assert.StartsWith(firstGlyph, Assert.Single(copy.Document!.Paragraphs).Text);
        Assert.Equal(PdfTextRecoveryOrder.ContentStream, Assert.Single(copy.Pages).ReadingOrder);
    }

    [Fact]
    public async Task MultipleOccurrencesOfAnImageCountAsOmittedArtworkWithoutCreatingText()
    {
        var writer = new NativePdfWriter("Image-only recovery evidence");
        var page = writer.AddPage(190, 240);
        var image = new NativePdfImage(1, 1, [8, 22, 101, 255]);
        page.DrawImage(image, new(9, 9, 12, 12));
        page.DrawImage(image, new(30, 9, 12, 12));
        using var output = new MemoryStream();
        writer.Write(output);
        byte[] bytes = output.ToArray();
        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 0, null, null, default, out _));
        var expected = LegacyPdfOracle.Recover(bytes, 0, null, null, null, default);
        var actual = await DocumentOutput.RecoverPdfTextAsync(new(0, new PdfDocument(Guid.NewGuid(), [.. bytes])));
        AssertRecoveryEqual(expected, actual);
        Assert.Null(actual.Document);
        Assert.Equal(2, Assert.Single(actual.Pages).OmittedImages);
    }

    [Theory]
    [InlineData(PdfEncryptionAlgorithm.Aes128)]
    [InlineData(PdfEncryptionAlgorithm.Aes256)]
    public async Task AuthorizedTextSearchAndRecoveryDecryptEmbeddedFontsAndContent(PdfEncryptionAlgorithm algorithm)
    {
        var pdf = await CreateWordPdf();
        await using var original = PdfSdk.FromDocument(pdf);
        var password = "text-reader".AsMemory();
        var secured = await PdfSdk.ProtectCopyAsync(original, password, "text-owner".AsMemory(),
            new(algorithm, AllowExtraction: true));
        Assert.True(NativePdfStructure.TryReadAuthorizedPageText(secured.Bytes.AsMemory(), password, 1,
            out var copy, default));
        Assert.Contains("Café", copy);
        Assert.True(NativePdfStructure.TryReadAuthorizedSearchPages(secured.Bytes.AsMemory(), password, 500,
            out var positions, default));
        Assert.Equal(3, positions.Length);

        using var oracle = UglyToad.PdfPig.PdfDocument.Open(secured.Bytes.ToArray(),
            new UglyToad.PdfPig.ParsingOptions { Password = new string(password.Span), UseActualText = true });
        Assert.Equal(UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(oracle.GetPage(1)), copy);
        NativePdfExternalTextTests.AssertGlyphs(oracle.GetPage(1), positions[0]);
        Assert.True(DocumentOutput.TryRecoverAuthorizedNativePdf(secured.Bytes.ToArray(), password, 5, null, null,
            default, out var recovered));
        AssertRecoveryEqual(LegacyPdfOracle.Recover(secured.Bytes.ToArray(), 5, null, new string(password.Span),
            null, default), recovered);
    }

    [Fact]
    public async Task NativeProtectedTextHonorsExtractionPermissionsEvenWithAValidPassword()
    {
        var pdf = await CreateWordPdf();
        await using var original = PdfSdk.FromDocument(pdf);
        var reader = "restricted-reader".AsMemory();
        var owner = "authorized-owner".AsMemory();
        var secured = await PdfSdk.ProtectCopyAsync(original, reader, owner, new(PdfEncryptionAlgorithm.Aes128));
        Assert.Equal(PdfAccessError.PermissionDenied, Assert.Throws<PdfAccessException>(() =>
            NativePdfStructure.TryReadAuthorizedPageText(secured.Bytes.AsMemory(), reader, 1, out _, default)).Error);
        Assert.Equal(PdfAccessError.PermissionDenied, Assert.Throws<PdfAccessException>(() =>
            NativePdfStructure.TryReadAuthorizedSearchPages(secured.Bytes.AsMemory(), reader, 500, out _, default)).Error);
        Assert.Equal(PdfAccessError.PermissionDenied, Assert.Throws<PdfAccessException>(() =>
            DocumentOutput.TryRecoverAuthorizedNativePdf(secured.Bytes.ToArray(), reader, 0, null, null, default, out _)).Error);
        Assert.True(NativePdfStructure.TryReadAuthorizedPageText(secured.Bytes.AsMemory(), owner, 1, out var copy, default));
        Assert.Contains("Café", copy);
    }

    private static byte[] StandardType1Document(string regularFont = "Helvetica")
    {
        using var output = new MemoryStream();
        var writer = new NativePdfObjects(output, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), regular = writer.Reserve(), emphasis = writer.Reserve();
        var content = new[]
        {
            "BT /F1 18 Tf 45 360 Td (Corpus shipping ledger) Tj ET",
            "n 10 20 30 40 re S\nBT /F2 20 Tf 45 360 Td (Final review) Tj ET",
            "BT /F1 18 Tf 45 360 Td (Final packing list) Tj ET"
        };
        var page = content.Select(_ => writer.Reserve()).ToArray();
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count {page.Length} /Kids [{string.Join(' ', page.Select(id => $"{id} 0 R"))}] " +
            $"/Resources << /Font << /F1 {regular} 0 R /F2 {emphasis} 0 R >> >> >>");
        writer.Object(regular, $"<< /Type /Font /Subtype /Type1 /BaseFont /{regularFont} >>");
        writer.Object(emphasis, "<< /Type /Font /Subtype /Type1 /BaseFont /Times-BoldItalic >>");
        for (int index = 0; index < page.Length; index++)
        {
            int stream = writer.Reserve();
            writer.Object(page[index], $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 360 480] /Contents {stream} 0 R >>");
            writer.Stream(stream, "", Encoding.ASCII.GetBytes(content[index]));
        }
        writer.Finish(catalog, 0);
        return output.ToArray();
    }

    private static async Task<PdfDocument> CreateWordPdf(bool includeSecondLine = false)
    {
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var plain = new TextFormat(family, 12);
        var first = new TextParagraph(Guid.NewGuid(), [new("Café  draft, ready.", plain)]);
        var last = new TextParagraph(Guid.NewGuid(), [new("Appendix ", plain with { Bold = true }), new("evidence", plain)]);
        var document = new TextDocument(Guid.NewGuid(), includeSecondLine
            ? [first, last, new TextParagraph(Guid.NewGuid(), [new("Other column", plain)], Alignment: ParagraphAlignment.Right)] : [first, last],
            new(290, 250, 24, 24, 24, 24))
        {
            SectionBreaks = [new(first.Id, TextSectionStart.OddPage, new(276, 251, 24, 24, 24, 24))]
        };
        var artifact = await DocumentOutput.RenderPdfAsync(new(0, document), "Recovered Word PDF");
        Assert.Contains(artifact.RendererVersion, new[] { DocumentOutput.NativeWordPdfVersion, DocumentOutput.NativeWordManagedPdfVersion });
        return new(Guid.NewGuid(), [.. artifact.Bytes]);
    }

    private static async Task<PdfDocument> CreateProsePdf()
    {
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var format = new TextFormat(family, 12);
        var heading = new TextFormat(family, 20, Bold: true);
        var emphasis = OperatingSystem.IsWindows() ? format with { Italic = true } : format with { PointSize = 13 };
        var first = new TextParagraph(Guid.NewGuid(), [new("Quarterly review", heading)]) { StyleId = "SectionTitle" };
        var body = new TextParagraph(Guid.NewGuid(),
        [
            new("Forecasts include ", format), new("approved work", format with { Bold = true }),
            new(" and supporting figures for the reporting period. The ", format),
            new("next review", emphasis),
            new(" follows the scheduled delivery, with comments recorded for each team.", format)
        ]) { StyleId = "BodyProse" };
        var second = new TextParagraph(Guid.NewGuid(), [new("Next steps", heading)]) { StyleId = "SectionTitle" };
        var ending = new TextParagraph(Guid.NewGuid(),
            [new("Update the estimates based on the remaining work. The results will be sent to each office before the meeting.", format)])
            { StyleId = "BodyProse" };
        var document = new TextDocument(Guid.NewGuid(),
            [first, body, second, ending, body with { Id = Guid.NewGuid() }, ending with { Id = Guid.NewGuid() }],
            new(340, 285, 28, 30, 28, 30))
        {
            Styles = new(
            [
                new("SectionTitle", "Section title", Properties: new(SpaceBefore: 12, SpaceAfter: 20)),
                new("BodyProse", "Body prose", Properties: new(SpaceBefore: 0, SpaceAfter: 18))
            ]),
            SectionBreaks = [new(body.Id), new(ending.Id)]
        };
        var artifact = await DocumentOutput.RenderPdfAsync(new(5, document), "Multiline recovery document");
        Assert.Contains(artifact.RendererVersion, new[] { DocumentOutput.NativeWordPdfVersion, DocumentOutput.NativeWordManagedPdfVersion });
        return new(Guid.NewGuid(), [.. artifact.Bytes]);
    }

    private static void AssertRecoveryEqual(PdfTextRecoveryResult expected, PdfTextRecoveryResult actual)
    {
        Assert.Equal(expected.SourceRevision, actual.SourceRevision);
        Assert.Equal(expected.SourcePageCount, actual.SourcePageCount);
        Assert.Equal(expected.Pages.ToArray(), actual.Pages.ToArray());
        Assert.Equal(expected.Notices.ToArray(), actual.Notices.ToArray());
        if (expected.Document is null)
        {
            Assert.Null(actual.Document);
            return;
        }

        var document = Assert.IsType<TextDocument>(actual.Document);
        Assert.Equal(expected.Document.Page, document.Page);
        Assert.Equal(expected.Document.GetSectionLayouts().Select(section => section.Page),
            document.GetSectionLayouts().Select(section => section.Page));
        Assert.Equal(expected.Document.Paragraphs.Length, document.Paragraphs.Length);
        for (int i = 0; i < document.Paragraphs.Length; i++)
        {
            Assert.Equal(expected.Document.Paragraphs[i].Role, document.Paragraphs[i].Role);
            Assert.Equal(expected.Document.Paragraphs[i].Runs.ToArray(), document.Paragraphs[i].Runs.ToArray());
        }
    }

    private sealed class RecordedProgress : IProgress<int>
    {
        internal List<int> Pages { get; } = [];
        public void Report(int value) => Pages.Add(value);
    }
}
