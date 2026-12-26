using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class PdfTextSelectionTests
{
    [Fact]
    public async Task SelectsAcrossLinesInReadingOrderWithTheSameResultInBothDirections()
    {
        await using var session = PdfSdk.FromDocument(TwoLineDocument());
        long revision = session.GetSnapshot().Revision;
        var page = await PdfSdk.ReadTextPageAsync(session, 1, revision);

        Assert.Equal(1, page.PageNumber);
        Assert.Equal(revision, page.Revision);
        Assert.True(page.HasText);
        Assert.Equal(4, page.GlyphCount);
        Assert.Null(page.HitTest(.02, .02));
        Assert.Equal(0, page.HitTest(.02, .02, nearest: true));

        var forward = page.Select(1, 2);
        var backward = page.Select(2, 1);
        var index = await PdfSdk.ReadTextIndexAsync(session, revision);
        Assert.Equal(session.DocumentId, index.DocumentId);
        Assert.Equal(revision, index.Revision);
        Assert.False(index.Incomplete);
        Assert.Equal(new PdfIndexedPage(1, page.Text), Assert.Single(index.Pages));
        var match = Assert.IsType<PdfTextSelection>(page.SelectText(1, 3));
        Assert.Equal(forward.Bounds.ToArray(), match.Bounds.ToArray());
        Assert.Equal(forward.Text, match.Text);
        Assert.Null(page.SelectText(2, 1));
        Assert.Null(page.SelectText(-1, 1));
        Assert.Null(page.SelectText(0, int.MaxValue));
        Assert.Null(page.SelectText(0, 0));
        Assert.Equal((1, revision, 1, 2), (forward.PageNumber, forward.Revision, forward.Start, forward.End));
        Assert.Equal((forward.Start, forward.End, forward.Text), (backward.Start, backward.End, backward.Text));
        Assert.Equal("B\nC", NormalizeLineBreaks(forward.Text));
        Assert.Equal(forward.Bounds.ToArray(), backward.Bounds.ToArray());
        Assert.Collection(forward.Bounds,
            bounds => Assert.Equal(1, HitCenter(page, bounds)),
            bounds => Assert.Equal(2, HitCenter(page, bounds)));
        Assert.True(forward.Bounds[0].Y + forward.Bounds[0].Height < forward.Bounds[1].Y);
        Assert.Throws<ArgumentOutOfRangeException>(() => page.Select(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.Select(0, page.GlyphCount));
        await AssertCode("REVISION_NOT_AVAILABLE", () => PdfSdk.ReadTextPageAsync(session, 1, revision + 1));
    }

    [Fact]
    public async Task KeepsUnicodeActualTextIndivisibleAtPhysicalGlyphBoundaries()
    {
        const string emoji = "\U0001F469\u200D\U0001F4BB";
        const string combining = "e\u0301";
        var document = CompositeDocument($$"""
            BT /F1 16 Tf 24 149 Td <0001> Tj
            /Span << /ActualText <{{ActualText(emoji)}}> >> BDC <0002> Tj EMC
            /Span << /ActualText <{{ActualText(combining)}}> >> BDC <0003> Tj EMC
            <0004> Tj ET
            """);
        await using var session = PdfSdk.FromDocument(document);
        var page = await PdfSdk.ReadTextPageAsync(session, 1);

        Assert.Equal(4, page.GlyphCount);
        var emojiUnit = page.Select(1, 1);
        Assert.Equal(emoji, emojiUnit.Text);
        int start = page.Text.IndexOf(emoji, StringComparison.Ordinal);
        Assert.Equal(emoji, page.SelectText(start, emoji.Length)?.Text);
        Assert.Null(page.SelectText(start, 2));
        Assert.Null(page.SelectText(start + 3, 2));
        Assert.Null(page.SelectText(page.Text.IndexOf(combining, StringComparison.Ordinal), 1));
        Assert.Equal(page.Text, Assert.Single((await PdfSdk.ReadTextIndexAsync(session)).Pages).Text);
        Assert.Equal(1, HitCenter(page, Assert.Single(emojiUnit.Bounds)));
        var combiningUnit = page.Select(2, 2);
        Assert.Equal(combining, combiningUnit.Text);
        Assert.Equal(2, HitCenter(page, Assert.Single(combiningUnit.Bounds)));
    }

    [Fact]
    public async Task CopiesVerticalColumnsInReadingOrderRatherThanContentStreamOrder()
    {
        var bytes = VerticalPdfSearchExample.CreatePdf(mappedEncoding: true);
        await using var session = PdfSdk.FromDocument(new PdfDocument(Guid.NewGuid(), bytes));
        var page = await PdfSdk.ReadTextPageAsync(session, 1);

        Assert.Equal(6, page.GlyphCount);
        var selection = page.Select(4, 1);
        var indexed = Assert.Single((await PdfSdk.ReadTextIndexAsync(session)).Pages);
        Assert.Equal(page.Text, indexed.Text);
        Assert.Equal(selection.Text, page.SelectText(indexed.Text.IndexOf(selection.Text, StringComparison.Ordinal), selection.Text.Length)?.Text);
        Assert.Equal("文書\n書中", NormalizeLineBreaks(selection.Text));
        Assert.Equal(2, selection.Bounds.Length);
        Assert.True(selection.Bounds[0].X > selection.Bounds[1].X + selection.Bounds[1].Width);
        Assert.Equal(1, HitCenter(page, Assert.Single(page.Select(1, 1).Bounds)));
        Assert.Equal(4, HitCenter(page, Assert.Single(page.Select(4, 4).Bounds)));
    }

    [Fact]
    public async Task HitTestingAndBoundsFollowTheCroppedAndRotatedPage()
    {
        var bytes = VerticalPdfSearchExample.CreatePdf(mappedEncoding: true, rotatedAndCropped: true);
        await using var session = PdfSdk.FromDocument(new PdfDocument(Guid.NewGuid(), bytes));
        var page = await PdfSdk.ReadTextPageAsync(session, 1);

        Assert.Equal(3, page.GlyphCount);
        var selection = page.Select(0, 2);
        Assert.Equal("中文書", selection.Text);
        var first = Assert.Single(page.Select(0, 0).Bounds);
        var last = Assert.Single(page.Select(2, 2).Bounds);
        Assert.True(first.X > last.X + last.Width);
        Assert.Equal(0, HitCenter(page, first));
        Assert.Equal(2, HitCenter(page, last));
        Assert.Null(page.HitTest(.2, .2));
        Assert.All(selection.Bounds, bounds =>
        {
            Assert.True(bounds.Width > 0 && bounds.Height > 0);
            Assert.InRange(bounds.X, 0, 1);
            Assert.InRange(bounds.Y, 0, 1);
            Assert.InRange(bounds.X + bounds.Width, 0, 1d + 1e-10);
            Assert.InRange(bounds.Y + bounds.Height, 0, 1d + 1e-10);
        });
        Assert.Equal(1, first.X + first.Width, 8);
        Assert.Equal(1, first.Y + first.Height, 8);
    }

    [Fact]
    public async Task VectorAndScannedPagesWithoutTextHaveNoSelectionTargets()
    {
        await using var vector = PdfSdk.FromDocument(SourcePdfPngExample.CreateDocument());
        await using var scan = PdfSdk.FromDocument(ScannedDocument());
        var vectorPage = await PdfSdk.ReadTextPageAsync(vector, 2);
        var scannedPage = await PdfSdk.ReadTextPageAsync(scan, 1);
        var index = await PdfSdk.ReadTextIndexAsync(scan);
        Assert.True(index.Incomplete);
        Assert.Empty(index.Pages);
        Assert.Null(scannedPage.SelectText(0, 1));

        Assert.Equal(2, vectorPage.PageNumber);
        foreach (var page in new[] { vectorPage, scannedPage })
        {
            Assert.False(page.HasText);
            Assert.Equal(0, page.GlyphCount);
            Assert.Null(page.HitTest(.5, .5));
            Assert.Null(page.HitTest(.5, .5, nearest: true));
            Assert.Throws<ArgumentOutOfRangeException>(() => page.Select(0, 0));
        }
    }

    [Fact]
    public async Task EnforcesExtractionPermissionsAndBindsAuthorizationToTheExactSource()
    {
        var plain = TwoLineDocument();
        await using var source = PdfSdk.FromDocument(plain);
        var encrypted = await PdfSdk.ProtectCopyAsync(source, "selection-reader".AsMemory(), "selection-owner".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128, AllowExtraction: false));
        await using var secured = PdfSdk.FromDocument(encrypted);
        await Assert.ThrowsAsync<WorksSdkException>(() => PdfSdk.ReadTextIndexAsync(secured));
        await AssertCode("PDF_PASSWORD_REQUIRED", () => PdfSdk.ReadTextPageAsync(secured, 1));

        using var reader = await PdfSdk.AuthorizeAsync(secured, "selection-reader".AsMemory());
        Assert.False(reader.Info.MayExtract);
        await AssertCode("PDF_PERMISSION_DENIED", () => PdfSdk.ReadTextPageAsync(secured, 1, authorization: reader));
        var denied = await Assert.ThrowsAsync<PdfAccessException>(() => reader.ReadTextPageAsync(1));
        Assert.Equal(PdfAccessError.PermissionDenied, denied.Error);

        using var owner = await PdfSdk.AuthorizeAsync(secured, "selection-owner".AsMemory());
        var page = await PdfSdk.ReadTextPageAsync(secured, 1, authorization: owner);
        Assert.Equal("B\nC", NormalizeLineBreaks(page.Select(1, 2).Text));
        await using var replaced = PdfSdk.FromDocument(new PdfDocument(encrypted.Id, plain.Bytes));
        Assert.Equal(secured.DocumentId, replaced.DocumentId);
        Assert.Equal(secured.GetSnapshot().Revision, replaced.GetSnapshot().Revision);
        await AssertCode("REVISION_CONFLICT", () => PdfSdk.ReadTextPageAsync(replaced, 1, authorization: owner));
    }

    [Fact]
    public async Task RespectsCancellationForSessionAndAuthorizedReads()
    {
        await using var session = PdfSdk.FromDocument(TwoLineDocument());
        using var access = await PdfSdk.AuthorizeAsync(session, ReadOnlyMemory<char>.Empty);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PdfSdk.ReadTextPageAsync(session, 1, cancellationToken: stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => access.ReadTextPageAsync(1, stop.Token));
    }

    private static int? HitCenter(PdfTextPage page, LogicalBounds bounds) =>
        page.HitTest(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);

    private static string NormalizeLineBreaks(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string ActualText(string value) => "FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(value));

    private static PdfDocument TwoLineDocument() => CompositeDocument("""
        BT /F1 16 Tf 24 149 Td <00010002> Tj
        1 0 0 1 24 90 Tm <00030004> Tj
        1 0 0 1 230 90 Tm <0001> Tj ET
        """);

    private static PdfDocument CompositeDocument(string program) =>
        new(Guid.NewGuid(), [.. NativePdfExternalTextTests.CompositeFixture(textProgram: program)]);

    private static PdfDocument ScannedDocument()
    {
        using var bytes = new MemoryStream();
        var writer = new NativePdfObjects(bytes, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve();
        int contents = writer.Reserve(), image = writer.Reserve();
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 100 100] /Contents {contents} 0 R " +
            $"/Resources << /XObject << /Scan {image} 0 R >> >> >>");
        writer.Stream(contents, "", "q 100 0 0 100 0 0 cm /Scan Do Q"u8);
        writer.Stream(image, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", [160]);
        writer.Finish(catalog, 0);
        return new(Guid.NewGuid(), [.. bytes.ToArray()]);
    }

    private static async Task AssertCode(string code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<WorksSdkException>(action)).Diagnostic.Code);
}
