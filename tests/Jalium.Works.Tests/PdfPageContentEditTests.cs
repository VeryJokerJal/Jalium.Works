using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Pdf;
using SkiaSharp;
using PdfFile = UglyToad.PdfPig.PdfDocument;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;

namespace Jalium.Works.Tests;

public sealed class PdfPageContentEditTests
{
    [Fact]
    public async Task ReplacesAnEmbeddedNativeRunAndValidatesTheOriginalFontAndAdjacentLocations()
    {
        var original = Fixture();
        await using var session = PdfSdk.FromDocument(original);
        var page = await PdfSdk.ReadPageContentAsync(session, 1);
        Assert.Null(page.UnavailableReason);
        var target = Assert.Single(page.Regions, item => item.Text == "UNIT 2211");
        Assert.InRange(target.Bounds.Left, .09, .11);
        var copy = await PdfSdk.ReplacePageContentAsync(session, new(1, target.Number, "UNIT 1122"));
        using var before = PdfFile.Open(original.Bytes.ToArray());
        using var after = PdfFile.Open(copy.Bytes.ToArray());
        Assert.Equal("UNIT 2211BAY 33", before.GetPage(1).Text);
        Assert.Equal("UNIT 1122BAY 33", after.GetPage(1).Text);
        Assert.Equal(before.GetPage(1).Letters[0].FontName, after.GetPage(1).Letters[0].FontName);
        Assert.Equal(before.GetPage(1).Letters[^1].StartBaseLine, after.GetPage(1).Letters[^1].StartBaseLine);
        Assert.Equal(before.GetPage(2).Text, after.GetPage(2).Text);
        Assert.Empty((await PdfSdk.SearchTextAsync(session, "UNIT 1122")).Hits);
        await using var reopened = PdfSdk.FromDocument(copy);
        Assert.Single((await PdfSdk.SearchTextAsync(reopened, "UNIT 1122")).Hits);
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfSdk.ReplacePageContentAsync(session, new(1, target.Number, "UNIT 9999")));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfSdk.ReplacePageContentAsync(session, new(1, target.Number, "UNIT 12")));
    }

    [Fact]
    public async Task ReplacesOneImageInvocationAndLeavesSharedImageUsesAtTheSameCoordinates()
    {
        var original = Fixture();
        await using var session = PdfSdk.FromDocument(original);
        var report = await PdfSdk.ReadPageContentAsync(session, 1);
        var images = report.Regions.Where(region => region.Kind == PdfContentKind.Image).ToArray();
        Assert.Equal(2, images.Length);
        Assert.All(images, image => Assert.Equal((4, 3), (image.PixelWidth, image.PixelHeight)));
        using var replacement = Bitmap(12, 6, new SKColor(70, 146, 187, 123));
        using var encoded = replacement.Encode(SKEncodedImageFormat.Png, 100);
        var copy = await PdfSdk.ReplacePageContentAsync(session, new(1, images[0].Number, EncodedImage: [.. encoded.AsSpan()]));
        using var before = PdfFile.Open(original.Bytes.ToArray());
        using var after = PdfFile.Open(copy.Bytes.ToArray());
        var originalImages = before.GetPage(1).GetImages().ToArray();
        var replaced = after.GetPage(1).GetImages().ToArray();
        Assert.Equal(2, replaced.Length);
        Assert.Equal((12, 6), (replaced[0].WidthInSamples, replaced[0].HeightInSamples));
        Assert.Equal((4, 3), (replaced[1].WidthInSamples, replaced[1].HeightInSamples));
        Assert.Equal(originalImages[0].BoundingBox, replaced[0].BoundingBox);
        Assert.Equal(originalImages[1].RawBytes.ToArray(), replaced[1].RawBytes.ToArray());
        Assert.Equal(Assert.Single(before.GetPage(2).GetImages()).RawBytes.ToArray(), Assert.Single(after.GetPage(2).GetImages()).RawBytes.ToArray());
        Assert.Equal(before.GetPage(1).Text, after.GetPage(1).Text);
        using var copyStream = new MemoryStream(copy.Bytes.ToArray());
        using var written = PdfSharpReader.Open(copyStream, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        var xobjects = written.Pages[0].Resources.Elements.GetDictionary("/XObject")!;
        var image = xobjects.Elements.GetDictionary(xobjects.Elements.Keys.Single(key => key.StartsWith("/WorksEdit", StringComparison.Ordinal)))!;
        byte[] alpha = image.Elements.GetDictionary("/SMask")!.Stream!.UnfilteredValue;
        Assert.Equal(72, alpha.Length);
        Assert.All(alpha, value => Assert.Equal(123, value));
    }

    [Fact]
    public async Task RefusesContentEditingOnTaggedAndEncryptedFiles()
    {
        using var input = new MemoryStream(Fixture().Bytes.ToArray());
        using var file = PdfSharpReader.Open(input, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);
        file.Internals.Catalog.Elements.SetValue("/StructTreeRoot", new PdfSharp.Pdf.PdfDictionary(file));
        using var bytes = new MemoryStream();
        file.Save(bytes, closeStream: false);
        await using var session = PdfSdk.FromDocument(new(Guid.NewGuid(), [.. bytes.ToArray()]));
        var report = await PdfSdk.ReadPageContentAsync(session, 1);
        Assert.Empty(report.Regions);
        Assert.Contains("语义标签", report.UnavailableReason);
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfSdk.ReplacePageContentAsync(session, new(1, 1, "other")));
        var protectedCopy = await PdfSdk.ProtectCopyAsync(session, "read".AsMemory(), "owner".AsMemory());
        await using var locked = PdfSdk.FromDocument(protectedCopy);
        await Assert.ThrowsAsync<InvalidDataException>(() => PdfSdk.ReadPageContentAsync(locked, 1));
    }

    private static PdfDocument Fixture()
    {
        using var data = new MemoryStream();
        using var file = SKDocument.CreatePdf(data);
        using var face = SKTypeface.FromFamilyName("monospace");
        using var font = new SKFont(face, 20) { Hinting = SKFontHinting.None };
        using var paint = new SKPaint { Color = SKColors.Black };
        using var bitmap = Bitmap(4, 3, SKColors.Chocolate);
        using var image = SKImage.FromBitmap(bitmap);
        var page = file.BeginPage(400, 320);
        page.DrawText("UNIT 2211", 40, 65, SKTextAlign.Left, font, paint);
        page.DrawText("BAY 33", 42, 107, SKTextAlign.Left, font, paint);
        page.DrawImage(image, new SKRect(40, 145, 105, 193));
        page.DrawImage(image, new SKRect(130, 145, 195, 193));
        file.EndPage();
        page = file.BeginPage(400, 320);
        page.DrawText("Other page", 40, 65, SKTextAlign.Left, font, paint);
        page.DrawImage(image, new SKRect(40, 145, 105, 193));
        file.EndPage();
        file.Close();
        return new(Guid.NewGuid(), ImmutableArray.Create(data.ToArray()));
    }

    private static SKBitmap Bitmap(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        return bitmap;
    }
}
