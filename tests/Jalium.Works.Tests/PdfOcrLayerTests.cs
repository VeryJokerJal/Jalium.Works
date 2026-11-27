using System.Collections.Immutable;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;
using PigFile = UglyToad.PdfPig.PdfDocument;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class PdfOcrLayerTests
{
    [Theory]
    [InlineData(0, PdfOcrRotation.None)]
    [InlineData(90, PdfOcrRotation.Clockwise270)]
    [InlineData(270, PdfOcrRotation.Clockwise90)]
    public async Task SearchLayerKeepsImagesCropRotationAndOriginalBytes(int pageRotation, PdfOcrRotation inputRotation)
    {
        var source = Scan(pageRotation);
        await using var session = PdfSdk.FromDocument(source);
        var result = Result(source, inputRotation, "OCR proposed words").CorrectLine(0, "Reviewed 交付𠀀 2026");
        var copy = await PdfSdk.CreateOcrSearchableCopyAsync(session, [result]);

        Assert.Equal(source.Bytes, PdfSdk.GetDocument(session).Bytes);
        Assert.NotEqual(source.Id, copy.Id);
        Assert.Empty(await DocumentOutput.FindPdfAsync(source.Bytes, "Reviewed"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(copy.Bytes, "OCR proposed"));
        var matches = await DocumentOutput.FindPdfAsync(copy.Bytes, "Reviewed 交付𠀀 2026");
        Assert.True(matches.Length == 1, $"Extracted: [{await DocumentOutput.ReadPdfTextAsync(copy.Bytes, 1)}]");
        using var original = PigFile.Open(source.Bytes.ToArray());
        using var exported = PigFile.Open(copy.Bytes.ToArray());
        Assert.Equal(original.NumberOfPages, exported.NumberOfPages);
        Assert.Equal(original.GetPage(1).GetImages().Single().RawBytes.ToArray(), exported.GetPage(1).GetImages().Single().RawBytes.ToArray());
        Assert.Equal(original.GetPage(2).GetImages().Single().RawBytes.ToArray(), exported.GetPage(2).GetImages().Single().RawBytes.ToArray());
        Assert.Empty(exported.GetPage(2).Letters);
        Assert.Equal(original.GetPage(1).CropBox.Bounds, exported.GetPage(1).CropBox.Bounds);
        Assert.Equal(original.GetPage(1).Rotation, exported.GetPage(1).Rotation);
    }

    [Fact]
    public async Task FullUnicodeLineCrossesFontSubsetsAndCollapsesRecognizerHanSpacing()
    {
        var source = Scan();
        await using var session = PdfSdk.FromDocument(source);
        string alphabet = new(Enumerable.Range(0x4e00, 280).Select(scalar => (char)scalar).ToArray());
        string expected = "扫描文字" + alphabet + "𠀀";
        var result = Result(source, PdfOcrRotation.None, "扫 描 文 字 " + alphabet + "𠀀");

        var copy = await PdfSdk.CreateOcrSearchableCopyAsync(session, [result]);
        Assert.Single(await DocumentOutput.FindPdfAsync(copy.Bytes, expected));
    }

    [Fact]
    public async Task RejectsStaleOverlappingProtectedAndInvalidResults()
    {
        var source = Scan();
        await using var session = PdfSdk.FromDocument(source);
        var result = Result(source, PdfOcrRotation.None, "Verified words");
        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.CreateOcrSearchableCopyAsync(session, [result with { SourceSha256 = "stale" }]));
        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.CreateOcrSearchableCopyAsync(session, [result, result]));
        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.CreateOcrSearchableCopyAsync(session, [result.CorrectLine(0, "")]));
        var copy = await PdfSdk.CreateOcrSearchableCopyAsync(session, [result]);
        await using var nowSearchable = PdfSdk.FromDocument(copy);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PdfSdk.CreateOcrSearchableCopyAsync(nowSearchable, [result with { SourceSha256 = PdfOcrLayer.Fingerprint(copy.Bytes) }]));
        var protectedPdf = await PdfSdk.ProtectCopyAsync(session, "user-key".AsMemory(), "owner-key".AsMemory());
        await using var protectedSession = PdfSdk.FromDocument(protectedPdf);
        await Assert.ThrowsAsync<InvalidDataException>(() => PdfSdk.CreateOcrSearchableCopyAsync(protectedSession,
            [result with { SourceSha256 = PdfOcrLayer.Fingerprint(protectedPdf.Bytes) }]));
        Assert.Equal(source.Bytes, PdfSdk.GetDocument(session).Bytes);
    }

    private static PdfOcrPage Result(ModelPdf source, PdfOcrRotation rotation, string text) =>
        new(1, "zh-Hans-CN", rotation, null, [new(text, new(.14, .28, .78, .45), [])])
        {
            SourceSha256 = PdfOcrLayer.Fingerprint(source.Bytes)
        };

    private static ModelPdf Scan(int rotation = 0)
    {
        using var pixels = new SKBitmap(40, 60);
        pixels.Erase(SKColors.SteelBlue);
        using var encoded = pixels.Encode(SKEncodedImageFormat.Png, 100);
        using var imageSource = new MemoryStream(encoded.ToArray());
        using var image = XImage.FromStream(imageSource);
        using var file = new PdfDocument();
        for (int index = 0; index < 2; index++)
        {
            var page = file.AddPage();
            page.Width = XUnit.FromPoint(216);
            page.Height = XUnit.FromPoint(310);
            page.Rotate = index == 0 ? rotation : 0;
            page.CropBox = new PdfRectangle(new XPoint(8, 13), new XPoint(209, 298));
            using var graphics = XGraphics.FromPdfPage(page);
            graphics.DrawImage(image, 0, 0, 216, 310);
        }
        using var bytes = new MemoryStream();
        file.Save(bytes, closeStream: false);
        return new(Guid.NewGuid(), ImmutableArray.Create(bytes.ToArray()));
    }
}
