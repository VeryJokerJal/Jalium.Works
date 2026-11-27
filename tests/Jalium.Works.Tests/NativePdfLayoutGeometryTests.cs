using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using LegacyPdf = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfLayoutGeometryTests
{
    [Fact]
    public async Task GeometryOnlyLayoutMatchesPriorPageSizesAndKeepsTheSourceBytes()
    {
        byte[] bytes = CreatePdf(
        [
            "",
            "/Rotate 180",
            "/MediaBox [80 100 900 800]",
            "/CropBox [1 2 530 890] /UserUnit 2.5",
            "/MediaBox [10 20 612.25 820] /CropBox [14 32 580 760] /Rotate -90"
        ]);
        Assert.True(NativePdfStructure.TryReadLayoutSizes(bytes, out var sizes, default));
        Assert.Equal(new (double, double)[] { (800, 602.25), (602.25, 800), (700, 820), (800, 520), (728, 566) }, sizes);
        using var previous = LegacyPdf.Open(bytes);
        Assert.Equal(Enumerable.Range(1, previous.NumberOfPages).Select(index =>
        {
            var page = previous.GetPage(index);
            return (page.Width, page.Height);
        }), sizes);

        await using var session = WorksSdk.FromDocument(new PdfDocument(Guid.NewGuid(), [.. bytes]));
        var layout = await session.LayoutAsync(options: new LayoutOptions(IncludeTextGeometry: false));
        Assert.Equal(sizes, layout.Pages.Select(page => (page.Bounds.Width, page.Bounds.Height)));
        Assert.True(bytes.AsSpan().SequenceEqual(layout.FixedPagePdf.AsSpan()));
        Assert.All(layout.Pages, page => Assert.Empty(page.Content));
    }

    [Theory]
    [InlineData("/CropBox [530 720 31 54]")]
    [InlineData("/CropBox [900 900 940 950]")]
    public async Task UnprovenCropKeepsPreviousGeometry(string pageFields)
    {
        byte[] bytes = CreatePdf([pageFields]);
        Assert.False(NativePdfStructure.TryReadLayoutSizes(bytes, out _, default));
        using var previous = LegacyPdf.Open(bytes);
        var expected = previous.GetPage(1);
        await using var session = WorksSdk.FromDocument(new PdfDocument(Guid.NewGuid(), [.. bytes]));
        var layout = await session.LayoutAsync(options: new LayoutOptions(IncludeTextGeometry: false));
        var page = Assert.Single(layout.Pages);
        Assert.Equal((expected.Width, expected.Height), (page.Bounds.Width, page.Bounds.Height));
    }

    private static byte[] CreatePdf(string[] pageFields)
    {
        using var stream = new MemoryStream();
        var writer = new NativePdfObjects(stream, default);
        int catalog = writer.Reserve(), pages = writer.Reserve();
        var children = pageFields.Select(_ => writer.Reserve()).ToArray();
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count {children.Length} /Kids [{string.Join(' ', children.Select(child => $"{child} 0 R"))}] " +
            "/MediaBox [10 20 612.25 820] /CropBox [31.12 53.7 530 720] /Rotate 90 >>");
        for (int index = 0; index < children.Length; index++)
            writer.Object(children[index], $"<< /Type /Page /Parent {pages} 0 R {pageFields[index]} >>");
        writer.Finish(catalog, 0);
        return stream.ToArray();
    }
}
