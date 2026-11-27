using Jalium.Works.Output;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

[Collection("PDFsharp font fixtures")]
public sealed class NativePdfRotatedTextTests
{
    [Theory]
    [InlineData(PdfFontEncoding.WinAnsi, 27.5)]
    [InlineData(PdfFontEncoding.WinAnsi, 90)]
    [InlineData(PdfFontEncoding.Unicode, -32)]
    [InlineData(PdfFontEncoding.Unicode, 180)]
    public async Task CopiesAndLocatesGenuinelyRotatedEmbeddedFontRuns(PdfFontEncoding encoding, double angle)
    {
        byte[] bytes = PdfSharpFixture(encoding, angle, pageRotation: 0);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        var nativePage = Assert.Single(pages);
        Assert.Contains(nativePage.Glyphs, glyph => glyph.IsRotated);
        using var oracle = PdfFile.Open(bytes);
        NativePdfExternalTextTests.AssertGlyphs(oracle.GetPage(1), nativePage);
        await AssertTextAndSearch(bytes);
    }

    [Theory]
    [InlineData(PdfFontEncoding.WinAnsi, 90, 0)]
    [InlineData(PdfFontEncoding.Unicode, 180, 12)]
    [InlineData(PdfFontEncoding.Unicode, 270, -40)]
    public async Task ProjectsSearchIntoTheCroppedAndRotatedPage(PdfFontEncoding encoding, int rotation, double angle)
    {
        byte[] bytes = PdfSharpFixture(encoding, angle, pageRotation: rotation);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        Assert.Equal(rotation, Assert.Single(pages).Frame.Rotation);
        await AssertTextAndSearch(bytes);
    }

    [Fact]
    public async Task ScalesAndMovesIndividualGlyphsAlongTheRotatedCompositeBaseline()
    {
        byte[] bytes = NativePdfExternalTextTests.CompositeFixture(textProgram: """
            BT /F1 12 Tf 80 Tz 0.2 Tc
            0.6 0.8 -0.8 0.6 42 59 Tm [<00010002> -400 <00030004>] TJ ET
            """);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var native, default));
        Assert.Equal("AB CD", native);
        Assert.Equal(await LegacyPdfOracle.ReadAsync([.. bytes], 1, default), native);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        var glyphs = Assert.Single(pages).Glyphs.ToArray();
        Assert.Equal(new NativePdfTextPoint(42, 59), glyphs[0].Start);
        Assert.Equal(42 + 7.2 * .8 * .6, glyphs[0].End.X, 6);
        Assert.Equal(59 + 7.2 * .8 * .8, glyphs[0].End.Y, 6);
        Assert.Equal(42 + (7.2 + 9 + .4 + 4.8) * .8 * .6, glyphs[2].Start.X, 6);
        Assert.Equal(59 + (7.2 + 9 + .4 + 4.8) * .8 * .8, glyphs[2].Start.Y, 6);
        var result = await DocumentOutput.SearchPdfTextAsync([.. bytes], "AB CD");
        var expected = await LegacyPdfOracle.SearchAsync([.. bytes], "AB CD", default);
        AssertSearchHit(expected, result);
    }

    [Theory]
    [InlineData("0.6 0.8 0 1")]
    [InlineData("-1 0 0.5 1")]
    public async Task CopiesAffineGlyphsAlongTheirTransformedBaselines(string transform)
    {
        byte[] bytes = NativePdfExternalTextTests.CompositeFixture(textProgram:
            $"BT /F1 12 Tf {transform} 42 59 Tm <00010002> Tj ET");
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal("AB", text);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 1, out var pages, default));
        using var oracle = PdfFile.Open(bytes);
        NativePdfExternalTextTests.AssertGlyphs(oracle.GetPage(1), Assert.Single(pages));
        var result = await DocumentOutput.SearchPdfTextAsync([.. bytes], "AB");
        var expected = await LegacyPdfOracle.SearchAsync([.. bytes], "AB", default);
        AssertSearchHit(expected, result);
    }

    [Fact]
    public void RejectsDegenerateTextTransforms()
    {
        byte[] bytes = NativePdfExternalTextTests.CompositeFixture(textProgram:
            "BT /F1 12 Tf 1 2 2 4 42 59 Tm <0001> Tj ET");
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 1, out _, default));
    }

    private static async Task AssertTextAndSearch(byte[] bytes)
    {
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var native, default));
        string legacy = await LegacyPdfOracle.ReadAsync([.. bytes], 1, default);
        Assert.Equal(string.Join(Environment.NewLine, "Café costs €12.50", "North  team (draft).", "Next line."), legacy);
        Assert.Equal(legacy, native);
        Assert.Equal(legacy, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));

        var output = await DocumentOutput.SearchPdfTextAsync([.. bytes], "North team");
        var reference = await LegacyPdfOracle.SearchAsync([.. bytes], "North team", default);
        AssertSearchHit(reference, output);
    }

    private static void AssertSearchHit(PdfTextSearchReport reference, PdfTextSearchReport output)
    {
        var hit = Assert.Single(Assert.Single(output.Hits).Occurrences);
        var expected = Assert.Single(Assert.Single(reference.Hits).Occurrences);
        Assert.Equal(expected.Preview, hit.Preview);
        var bounds = Assert.Single(hit.Bounds);
        var expectedBounds = Assert.Single(expected.Bounds);
        Assert.Equal(expectedBounds.X, bounds.X, 6);
        Assert.Equal(expectedBounds.Y, bounds.Y, 6);
        Assert.Equal(expectedBounds.Width, bounds.Width, 6);
        Assert.Equal(expectedBounds.Height, bounds.Height, 6);
    }

    internal static byte[] PdfSharpFixture(PdfFontEncoding encoding, double angle, int pageRotation)
    {
        GlobalFontSettings.ResetFontManagement();
        try
        {
            GlobalFontSettings.FontResolver = new NativePdfExternalTextTests.FixtureFontResolver();
            using var document = new PdfDocument();
            var page = document.AddPage();
            page.Rotate = pageRotation;
            if (pageRotation != 0)
                page.CropBox = new PdfRectangle(new XPoint(12, 23), new XPoint(page.Width.Point - 17, page.Height.Point - 22));
            using (var canvas = XGraphics.FromPdfPage(page))
            {
                var font = new XFont("Fixture regular", 12, XFontStyleEx.Regular, new XPdfFontOptions(encoding));
                canvas.DrawString("Café costs €12.50", font, XBrushes.Black, new XPoint(48, 72));
                canvas.RotateAtTransform(angle, new XPoint(275, 275));
                canvas.DrawString("North  team (draft).", font, XBrushes.Black, new XPoint(275, 275));
                canvas.DrawString("Next line.", font, XBrushes.Black, new XPoint(275, 309));
            }
            using var output = new MemoryStream();
            document.Save(output, closeStream: false);
            return output.ToArray();
        }
        finally { GlobalFontSettings.ResetFontManagement(); }
    }
}
