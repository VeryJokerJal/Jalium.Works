using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;

namespace Jalium.Works.Tests;

public sealed class NativePdfVerticalTextTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopiesRightColumnFirstAndFindsACjkPhraseAcrossColumns(bool mappedEncoding)
    {
        var pdf = VerticalPdfSearchExample.CreatePdf(mappedEncoding);
        Assert.Equal($"中文書{Environment.NewLine}書中文", await DocumentOutput.ReadPdfTextAsync(pdf, 1));
        await using var session = PdfSdk.FromDocument(new PdfDocument(Guid.NewGuid(), pdf));
        var recovered = await PdfSdk.RecoverTextAsync(session);
        var text = Assert.IsType<TextDocument>(recovered.Document);
        Assert.Equal(new[] { "中文書", "書中文" }, text.Paragraphs.Select(paragraph => paragraph.Text));
        Assert.Equal(PdfTextRecoveryOrder.Geometric, Assert.Single(recovered.Pages).ReadingOrder);

        var phrase = await DocumentOutput.SearchPdfTextAsync(pdf, "文書書中");
        Assert.Equal(1, phrase.PagesWithText);
        var matches = Assert.Single(phrase.Hits);
        Assert.Equal(1, matches.Count);
        var bounds = Assert.Single(matches.Occurrences).Bounds;
        Assert.Equal(2, bounds.Length);
        Assert.True(bounds[0].X > bounds[1].X + bounds[1].Width);
        var repeated = await DocumentOutput.SearchPdfTextAsync(pdf, "中文");
        var occurrences = Assert.Single(repeated.Hits).Occurrences;
        Assert.Equal(2, occurrences.Length);
        Assert.True(Assert.Single(occurrences[0].Bounds).X > Assert.Single(occurrences[1].Bounds).X);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsesBothW2FormsAndDw2BeforeCropAndRotation(bool mappedEncoding)
    {
        var pdf = VerticalPdfSearchExample.CreatePdf(mappedEncoding, rotatedAndCropped: true);
        Assert.True(NativePdfStructure.TryReadUnclippedTextPages(pdf.AsMemory(), 1, out var pages, default));
        var page = Assert.Single(pages);
        Assert.Equal(90, page.Frame.Rotation);
        var glyphs = page.Glyphs.ToArray();
        Assert.Equal("中文書", string.Concat(glyphs.Select(g => g.Value)));
        Assert.All(glyphs, glyph => Assert.True(glyph.IsVertical));
        AssertGlyph(glyphs[0], 153, 137, 202.70, 135.24, 218.40, 153.22);
        AssertGlyph(glyphs[1], 137, 113, 200.14, 118.06, 218.30, 136.06);
        AssertGlyph(glyphs[2], 113, 92, 205.24, 96.54, 222.80, 114.62);

        var search = await DocumentOutput.SearchPdfTextAsync(pdf, "中文書");
        var bounds = Assert.Single(Assert.Single(Assert.Single(search.Hits).Occurrences).Bounds);
        Assert.Equal((96.54 - 10) / 140, bounds.X, 8);
        Assert.Equal((200.14 - 20) / 194, bounds.Y, 8);
        Assert.Equal(1, bounds.X + bounds.Width, 8);
        Assert.Equal(1, bounds.Y + bounds.Height, 8);
    }

    [Fact]
    public void DerivesMissingVerticalMetricsFromThePdfDefaultsAndEachCidsHorizontalWidth()
    {
        var pdf = VerticalPdfSearchExample.CreatePdf(mappedEncoding: false, defaultVerticalMetrics: true);
        Assert.True(NativePdfStructure.TryReadSearchPages(pdf.AsMemory(), 1, out var pages, default));
        var right = Assert.Single(pages).Glyphs.Where(glyph => glyph.Start.X == 210).ToArray();
        Assert.Equal("中文書", string.Concat(right.Select(glyph => glyph.Value)));
        AssertGlyph(right[0], 153, 133, 204.10, 134.04, 219.80, 152.02);
        AssertGlyph(right[1], 133, 113, 200.94, 114.06, 219.10, 132.06);
        AssertGlyph(right[2], 113, 93, 205.24, 93.94, 222.80, 112.02);
    }

    private static void AssertGlyph(NativePdfTextGlyph glyph, double start, double end,
        double left, double bottom, double right, double top)
    {
        Assert.Equal(new(210, start), glyph.Start);
        Assert.Equal(new(210, end), glyph.End);
        var ink = Assert.IsType<NativePdfBox>(glyph.Ink);
        Assert.Equal(left, ink.Left, 8);
        Assert.Equal(bottom, ink.Bottom, 8);
        Assert.Equal(right, ink.Right, 8);
        Assert.Equal(top, ink.Top, 8);
    }
}
