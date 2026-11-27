using System.Collections.Immutable;
using System.Text;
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
        Assert.True(NativePdfStructure.TryReadOcrTextPresence(source.Bytes.AsMemory(), new HashSet<int> { 1, 2 }, 2,
            out var originalText, default));
        Assert.Empty(originalText!);
        await using var session = PdfSdk.FromDocument(source);
        const string reviewed = "Reviewed 交付𠀀 2026";
        var result = Result(source, inputRotation, "OCR proposed words").CorrectLine(0, reviewed);
        var copy = await PdfSdk.CreateOcrSearchableCopyAsync(session, [result]);
        Assert.True(NativePdfStructure.TryReadOcrTextPresence(copy.Bytes.AsMemory(), new HashSet<int> { 1, 2 }, 2,
            out var existingText, default));
        Assert.Equal(1, Assert.Single(existingText!));

        Assert.Equal(source.Bytes, PdfSdk.GetDocument(session).Bytes);
        Assert.NotEqual(source.Id, copy.Id);
        Assert.Empty(await DocumentOutput.FindPdfAsync(source.Bytes, "Reviewed"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(copy.Bytes, "OCR proposed"));
        await AssertNativeTextAndSearchMatchesCompatibility(copy, reviewed, reviewed);
        using var original = PigFile.Open(source.Bytes.ToArray());
        using var exported = PigFile.Open(copy.Bytes.ToArray());
        Assert.Equal(original.NumberOfPages, exported.NumberOfPages);
        Assert.Equal(original.GetPage(1).GetImages().Single().RawBytes.ToArray(), exported.GetPage(1).GetImages().Single().RawBytes.ToArray());
        Assert.Equal(original.GetPage(2).GetImages().Single().RawBytes.ToArray(), exported.GetPage(2).GetImages().Single().RawBytes.ToArray());
        Assert.Empty(exported.GetPage(2).Letters);
        Assert.Equal(original.GetPage(1).CropBox.Bounds, exported.GetPage(1).CropBox.Bounds);
        Assert.Equal(original.GetPage(1).Rotation, exported.GetPage(1).Rotation);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("q 0.25 g 5 8 20 25 re f Q", false)]
    [InlineData("BT /F1 12 Tf 1 0 0 1 20 200 Tm [(  ) 40 <20>] TJ ET", false)]
    [InlineData("BT /F1 12 Tf 3 Tr 1 0 0 1 20 200 Tm (Already hidden) Tj ET", true)]
    [InlineData("/Span << /ActualText (Replacement) >> BDC BT /F1 12 Tf 1 0 0 1 20 200 Tm ( ) Tj ET EMC", true)]
    [InlineData("/Span << /ActualText (  ) >> BDC BT /F1 12 Tf 3 Tr 1 0 0 1 20 200 Tm (Literal) Tj ET EMC", false)]
    [InlineData("/Span << /ActualText <FEFF00AD> >> BDC BT /F1 12 Tf 1 0 0 1 20 200 Tm (Literal) Tj ET EMC", false)]
    [InlineData("/Span << /ActualText (No glyphs) >> BDC EMC", false)]
    public void NativeGuardMatchesPdfPigLetterPresence(string? content, bool expected)
    {
        var source = TextGuardFixture(content);
        using var legacy = PigFile.Open(source.Bytes.ToArray(), new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
        Assert.Equal(expected, legacy.GetPage(1).Letters.Any(letter => !string.IsNullOrWhiteSpace(letter.Value)));
        Assert.True(NativePdfStructure.TryReadOcrTextPresence(source.Bytes.AsMemory(), new HashSet<int> { 1 }, 1,
            out var found, default));
        Assert.Equal(expected, found!.Contains(1));
    }

    [Fact]
    public async Task NativeGuardUsesNamedActualTextToRejectDuplicateOcr()
    {
        const string content = "/Span /Replacement BDC BT /F1 12 Tf 1 0 0 1 20 200 Tm ( ) Tj ET EMC";
        var source = TextGuardFixture(content, namedProperties: true);
        Assert.True(NativePdfStructure.TryReadOcrTextPresence(source.Bytes.AsMemory(), new HashSet<int> { 1 }, 1,
            out var found, default));
        Assert.Contains(1, found!);
        await using var session = PdfSdk.FromDocument(source);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PdfSdk.CreateOcrSearchableCopyAsync(session, [Result(source, PdfOcrRotation.None, "Duplicate OCR")]));
        Assert.Equal(source.Bytes, PdfSdk.GetDocument(session).Bytes);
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
        await AssertNativeTextAndSearchMatchesCompatibility(copy, expected, expected);
    }

    [Theory]
    [InlineData(0, PdfOcrRotation.None)]
    [InlineData(90, PdfOcrRotation.Clockwise270)]
    public async Task NativeTextReadingKeepsSeparateOcrLines(int pageRotation, PdfOcrRotation inputRotation)
    {
        var source = Scan(pageRotation);
        var result = Result(source, inputRotation, "Project outline") with
        {
            Lines = [new("Project outline", new(.14, .12, .78, .23), []),
                new("review notes", new(.14, .61, .78, .73), [])]
        };
        await using var session = PdfSdk.FromDocument(source);
        var copy = await PdfSdk.CreateOcrSearchableCopyAsync(session, [result]);
        await AssertNativeTextAndSearchMatchesCompatibility(copy, "Project outline review notes",
            "Project outline" + Environment.NewLine + "review notes");
    }

    [Fact]
    public void ArbitraryInvisibleFontRemainsOnCompatibilityReader()
    {
        const string content = "/Span << /ActualText (Replacement) >> BDC BT /F1 12 Tf 3 Tr 1 0 0 1 20 200 Tm (Literal) Tj ET EMC";
        var bytes = TextGuardFixture(content).Bytes.AsMemory();
        Assert.True(NativePdfStructure.TryReadOcrTextPresence(bytes, new HashSet<int> { 1 }, 1, out var found, default));
        Assert.Equal(1, Assert.Single(found!));
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out _, default));
    }

    private static async Task AssertNativeTextAndSearchMatchesCompatibility(ModelPdf copy, string phrase, string expectedText)
    {
        Assert.True(NativePdfStructure.TryReadPageText(copy.Bytes.AsMemory(), 1, out var text, default));
        Assert.Equal(expectedText, text);
        Assert.Equal(await LegacyPdfOracle.ReadAsync(copy.Bytes, 1, default), text);
        Assert.Equal(text, await DocumentOutput.ReadPdfTextAsync(copy.Bytes, 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(copy.Bytes.AsMemory(), 500, out var pages, default));
        Assert.Equal(2, pages.Length);
        Assert.Empty(pages[1].Glyphs);

        var legacy = await LegacyPdfOracle.SearchAsync(copy.Bytes, phrase, default);
        var native = await DocumentOutput.SearchPdfTextAsync(copy.Bytes, phrase);
        Assert.Equal(legacy.PageCount, native.PageCount);
        Assert.Equal(legacy.PagesWithText, native.PagesWithText);
        Assert.Equal(legacy.PagesWithoutText.AsEnumerable(), native.PagesWithoutText.AsEnumerable());
        var expected = Assert.Single(Assert.Single(legacy.Hits).Occurrences);
        var actual = Assert.Single(Assert.Single(native.Hits).Occurrences);
        Assert.Equal(expected.Preview, actual.Preview);
        Assert.NotEmpty(expected.Bounds);
        Assert.Equal(expected.Bounds.Length, actual.Bounds.Length);
        for (int index = 0; index < expected.Bounds.Length; index++)
        {
            Assert.Equal(expected.Bounds[index].X, actual.Bounds[index].X, 8);
            Assert.Equal(expected.Bounds[index].Y, actual.Bounds[index].Y, 8);
            Assert.Equal(expected.Bounds[index].Width, actual.Bounds[index].Width, 8);
            Assert.Equal(expected.Bounds[index].Height, actual.Bounds[index].Height, 8);
        }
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

    private static ModelPdf TextGuardFixture(string? content, bool namedProperties = false)
    {
        using var file = new PdfDocument();
        var page = file.AddPage();
        if (content is not null)
        {
            var font = new PdfDictionary(file);
            font.Elements.SetName("/Type", "/Font");
            font.Elements.SetName("/Subtype", "/Type1");
            font.Elements.SetName("/BaseFont", "/Helvetica");
            font.Elements.SetName("/Encoding", "/WinAnsiEncoding");
            var fonts = new PdfDictionary(file);
            fonts.Elements.SetValue("/F1", font);
            page.Resources.Elements.SetValue("/Font", fonts);
            if (namedProperties)
            {
                var replacement = new PdfDictionary(file);
                replacement.Elements.SetString("/ActualText", "Named replacement text");
                var properties = new PdfDictionary(file);
                properties.Elements.SetValue("/Replacement", replacement);
                page.Resources.Elements.SetValue("/Properties", properties);
            }
            page.Contents.AppendContent().CreateStream(Encoding.ASCII.GetBytes(content));
        }
        using var bytes = new MemoryStream();
        file.Save(bytes, closeStream: false);
        return new(Guid.NewGuid(), ImmutableArray.Create(bytes.ToArray()));
    }
}
