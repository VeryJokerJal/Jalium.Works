using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;

namespace Jalium.Works.Tests;

public sealed class PdfPageLinkTests
{
    [Fact]
    public async Task SeparatesWrappedRegionsAndUsesTheRotatedCropAndTaggedTabOrder()
    {
        var source = Fixture();
        Assert.True(NativePdfStructure.TryReadPageLinks(source.Bytes.AsMemory(), 1, out var native, default));
        Assert.Equal([1, 0, 2], native.Select(link => link.Index));
        await using var session = PdfSdk.FromDocument(source);
        var links = await PdfSdk.ReadPageLinksAsync(session, 1, session.GetSnapshot().Revision);

        Assert.Collection(links,
            web =>
            {
                Assert.Equal(new PdfAnnotationAddress(1, 1), web.Annotation);
                Assert.Equal("Web guide", web.Label);
                Assert.Equal("https://example.invalid/guide?q=works", web.ExternalUri?.AbsoluteUri);
                Assert.Null(web.Destination);
                var fallback = Assert.Single(web.Regions);
                Assert.True(fallback.Contains(.42, .15));
                Assert.False(fallback.Contains(.56, .15));
            },
            wrapped =>
            {
                Assert.Equal(new PdfAnnotationAddress(1, 0), wrapped.Annotation);
                Assert.Equal("跨行", wrapped.Label);
                Assert.Equal(new PdfPageDestination(2, .44, 90.0 / 350), wrapped.Destination);
                Assert.Null(wrapped.ExternalUri);
                Assert.Equal(2, wrapped.Regions.Length);
                Assert.Equal(0, wrapped.Regions[0].Bounds.Top, 8);
                Assert.True(wrapped.Regions[0].Contains(.8, .12));
                Assert.True(wrapped.Regions[1].Contains(.58, .55));
                Assert.DoesNotContain(wrapped.Regions, region => region.Contains(.70, .34));
            },
            email =>
            {
                Assert.Equal("mailto:reader@example.invalid", email.Label);
                Assert.Equal("mailto:reader@example.invalid", email.ExternalUri?.AbsoluteUri);
            });
        Assert.Empty(await PdfSdk.ReadPageLinksAsync(session, 2));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => PdfSdk.ReadPageLinksAsync(session, 3));
    }

    [Fact]
    public async Task FullPageReorderFollowsTheDestinationObjectAndChangesTheLinkAddressPage()
    {
        var source = Fixture();
        var reordered = await PdfSdk.ComposePagesAsync([source], [new(0, 2), new(0, 1)], "PDF link order", allowLoss: true);
        await using var session = PdfSdk.FromDocument(reordered.Document);
        Assert.Empty(await PdfSdk.ReadPageLinksAsync(session, 1));
        var links = await PdfSdk.ReadPageLinksAsync(session, 2);
        var internalLink = Assert.Single(links, link => link.Destination is not null);
        Assert.Equal(new PdfAnnotationAddress(2, 0), internalLink.Annotation);
        Assert.Equal(new PdfPageDestination(1, .44, 90.0 / 350), internalLink.Destination);
        Assert.Equal("https://example.invalid/guide?q=works", links[0].ExternalUri?.AbsoluteUri);
    }

    [Fact]
    public void AngledLinkClipsAtTheVisibleBoundaryAndKeepsItsNonrectangularHitArea()
    {
        var regions = NativePdfLinkGeometry.Project(new(0, 0, 100, 100), 270, new(-10, 15, 70, 85),
            [-10, 50, 30, 15, 70, 50, 30, 85]);
        var polygon = Assert.Single(regions);
        var area = new PdfPageLinkRegion([.. polygon.Select(point => new PdfAnnotationPoint(point.X, point.Y))]);
        Assert.Equal(5, area.Points.Length);
        Assert.Equal(1, area.Bounds.Bottom);
        Assert.True(area.Contains(.5, .85));
        Assert.False(area.Contains(.17, .96));
    }

    [Theory]
    [InlineData(PdfEncryptionAlgorithm.Aes128)]
    [InlineData(PdfEncryptionAlgorithm.Aes256)]
    public async Task AuthorizedViewingCanFollowLinksWhileTextExtractionStaysDenied(PdfEncryptionAlgorithm algorithm)
    {
        await using var source = PdfSdk.FromDocument(Fixture());
        var protectedCopy = await PdfSdk.ProtectCopyAsync(source, "link-reader".AsMemory(), "link-owner".AsMemory(),
            new(algorithm, AllowExtraction: false));
        await using var locked = PdfSdk.FromDocument(protectedCopy);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            PdfSdk.ReadPageLinksAsync(locked, 1))).Error);

        using var access = await PdfSdk.AuthorizeAsync(locked, "link-reader".AsMemory());
        Assert.False(access.Info.MayExtract);
        var links = await access.ReadPageLinksAsync(1);
        Assert.Equal([1, 0, 2], links.Select(link => link.Annotation.Index));
        Assert.Equal("https://example.invalid/guide?q=works", links[0].ExternalUri?.AbsoluteUri);
        Assert.Equal("跨行", links[1].Label);
        Assert.Equal(new PdfPageDestination(2, .44, 90.0 / 350), links[1].Destination);
        Assert.Equal(PdfAccessError.PermissionDenied, (await Assert.ThrowsAsync<PdfAccessException>(() => access.ReadPageTextAsync(1))).Error);
        access.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.ReadPageLinksAsync(1));
    }

    [Theory]
    [InlineData("/guide", "https://example.invalid/guide")]
    [InlineData("chapter#summary", "https://example.invalid/manual/chapter#summary")]
    [InlineData("https://münich.example/page", "https://xn--mnich-kva.example/page")]
    [InlineData("file:///tmp/passages", null)]
    [InlineData("https://user@example.invalid/guide", null)]
    [InlineData("https://example.invalid/\u202E", null)]
    [InlineData("mailto:reader@example.invalid?body=one%0D%0Atwo", "mailto:reader@example.invalid?body=one%0D%0Atwo")]
    [InlineData("mailto:reader@example.invalid?subject=one%0D%0Atwo", null)]
    [InlineData("javascript:ignored", null)]
    public void ResolvesDisplayableAddressesWithoutActivatingOtherSchemes(string value, string? expected) =>
        Assert.Equal(expected, NativePdfLinkGeometry.Address(value, "https://example.invalid/manual/index.html")?.AbsoluteUri);

    private static PdfDocument Fixture()
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R /Names << /Dests 13 0 R >> /URI << /Base (https://example.invalid/doc/) >> /StructTreeRoot 14 0 R >>",
            "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] /MediaBox [0 0 300 400] /Resources << >> >>",
            "<< /Type /Page /Parent 2 0 R /CropBox [20 30 220 330] /Rotate 90 /Annots 5 0 R /Tabs /S >>",
            "<< /Type /Page /Parent 2 0 R /CropBox [-10 -10 250 350] >>",
            "[6 0 R 7 0 R << /Subtype /Link /Rect [31 50 85 75] /A << /S /URI /URI (mailto:reader@example.invalid) >> >> 8 0 R 9 0 R 10 0 R 11 0 R 12 0 R]",
            "<< /Type /Annot /Subtype /Link /Rect [10 190 195 280] /Contents <FEFF8DE8884C> /Dest (target) " +
            "/QuadPoints [10 258 115 258 115 280 10 280 65 190 195 190 65 216 195 216] >>",
            "<< /Type /Annot /Subtype /Link /Rect [30 150 80 171] /Contents (Web guide) /A << /S /URI /URI (/guide?q=works) >> " +
            "/QuadPoints [19 150 80 150 80 171 30 171] >>",
            "<< /Subtype /Link /Rect [35 70 110 96] /F 32 /Dest [4 0 R /Fit] >>",
            "<< /Subtype /Link /Rect [/bad] /Dest [4 0 R /Fit] >>",
            "<< /Subtype /Link /Rect [36 73 110 97] /A << /S /Launch /F (ignored) >> >>",
            "<< /Subtype /Link /Rect [37 74 110 98] /A << /S /URI /URI (file:///tmp/ignored) >> >>",
            "<< /Subtype /Link /Rect [38 75 110 99] /A << /S /GoTo /D [4 0 R /Fit] /Next << /S /Named /N /NextPage >> >> >>",
            "<< /Names [(target) << /D [4 0 R /XYZ 110 260 null] >>] >>",
            "<< /Type /StructTreeRoot /K [<< /Type /StructElem /S /Link /K [0 << /Type /OBJR /Obj 7 0 R /Pg 3 0 R >>] >> " +
            "<< /Type /StructElem /S /Link /K << /Type /OBJR /Obj 6 0 R /Pg 3 0 R >> >>] >>"
        ];
        using var stream = new MemoryStream();
        var writer = new NativePdfObjects(stream, default);
        foreach (string _ in objects) writer.Reserve();
        writer.Begin();
        for (int index = 0; index < objects.Length; index++) writer.Object(index + 1, objects[index]);
        writer.Finish(1, 0);
        return new PdfDocument(Guid.NewGuid(), [.. stream.ToArray()]);
    }
}
