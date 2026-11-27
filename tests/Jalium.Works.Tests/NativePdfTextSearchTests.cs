using System.Numerics;
using Jalium.Works.Output;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;
using LegacyPdf = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfTextSearchTests
{
    [Fact]
    public async Task ZeroWidthJoinControlsKeepTheirTextAndHaveNoSearchRectangle()
    {
        const string text = "Audit\u200C\u200Dtrail";
        byte[] bytes = Fixture(0, value: text);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var copied, default));
        Assert.Equal(text, copied);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 2, out var pages, default));
        var glyphs = pages[0].Glyphs.ToArray();
        Assert.Equal(text, string.Concat(glyphs.Select(glyph => glyph.Value)));
        Assert.All(glyphs[5..7], glyph =>
        {
            Assert.Equal(glyph.Start, glyph.End);
            Assert.Null(glyph.Ink);
        });
        var result = await DocumentOutput.SearchPdfTextAsync([.. bytes], text);
        Assert.NotEmpty(Assert.Single(Assert.Single(result.Hits).Occurrences).Bounds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(90)]
    public async Task UsesEmbeddedGlyphBoundsAndPreservesExistingSearchGeometry(int degrees)
    {
        byte[] bytes = Fixture(degrees);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        using var legacy = LegacyPdf.Open(bytes, new() { UseActualText = true });
        var actual = pages[0].Glyphs.ToArray();
        var expected = legacy.GetPage(1).Letters;
        Assert.Equal("Audit  trail", string.Concat(actual.Select(glyph => glyph.Value)));
        Assert.Equal(expected.Count, actual.Length);
        for (int i = 0; i < actual.Length; i++)
        {
            var glyph = actual[i];
            var letter = expected[i];
            Assert.Equal(letter.Value, glyph.Value);
            Assert.Equal(letter.StartBaseLine.X, glyph.Start.X, 4);
            Assert.Equal(letter.StartBaseLine.Y, glyph.Start.Y, 4);
            Assert.Equal(letter.EndBaseLine.X, glyph.End.X, 4);
            Assert.Equal(letter.EndBaseLine.Y, glyph.End.Y, 4);
            Assert.Equal(letter.PointSize, glyph.PointSize, 4);
            if (string.IsNullOrWhiteSpace(glyph.Value)) continue;
            var box = letter.BoundingBox;
            double[] xs = [box.BottomLeft.X, box.BottomRight.X, box.TopLeft.X, box.TopRight.X];
            double[] ys = [box.BottomLeft.Y, box.BottomRight.Y, box.TopLeft.Y, box.TopRight.Y];
            var ink = Assert.IsType<NativePdfBox>(glyph.Ink);
            Assert.Equal(xs.Min(), ink.Left, 4);
            Assert.Equal(xs.Max(), ink.Right, 4);
            Assert.Equal(ys.Min(), ink.Bottom, 4);
            Assert.Equal(ys.Max(), ink.Top, 4);
        }

        var result = await DocumentOutput.SearchPdfTextAsync([.. bytes], "AUDIT    TRAIL");
        var prior = await LegacyPdfOracle.SearchAsync([.. bytes], "AUDIT    TRAIL", default);
        Assert.Equal(2, result.PageCount);
        Assert.Equal(1, result.PagesWithText);
        Assert.Equal(2, Assert.Single(result.PagesWithoutText));
        var match = Assert.Single(result.Hits);
        var oldMatch = Assert.Single(prior.Hits);
        Assert.Equal(oldMatch.Count, match.Count);
        Assert.Equal(oldMatch.Preview, match.Preview);
        var boxResult = Assert.Single(Assert.Single(match.Occurrences).Bounds);
        var oldBox = Assert.Single(Assert.Single(oldMatch.Occurrences).Bounds);
        Assert.Equal(oldBox.X, boxResult.X, 6);
        Assert.Equal(oldBox.Y, boxResult.Y, 6);
        Assert.Equal(oldBox.Width, boxResult.Width, 6);
        Assert.Equal(oldBox.Height, boxResult.Height, 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CutGlyphsKeepSearchableTextAndCompatibilityHighlights(bool actualText)
    {
        byte[] bytes = Fixture(0, cut: true, actualText);
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out var declined, default));
        Assert.True(declined.IsDefault);
        Assert.True(NativePdfStructure.TryReadUnclippedTextPages(bytes, 500, out var pages, default));
        Assert.Equal("Audit  trail", string.Concat(pages[0].Glyphs.Select(glyph => glyph.Value)));
        var results = await DocumentOutput.SearchPdfTextAsync([.. bytes], "audit trail");
        var previous = await LegacyPdfOracle.SearchAsync([.. bytes], "audit trail", default);
        Assert.Equal(previous.Hits.Select(hit => hit.Count), results.Hits.Select(hit => hit.Count));
        Assert.Equal(previous.Hits.SelectMany(hit => hit.Occurrences).SelectMany(hit => hit.Bounds),
            results.Hits.SelectMany(hit => hit.Occurrences).SelectMany(hit => hit.Bounds));
    }

    [Fact]
    public async Task ActualTextSearchKeepsTheFirstPhysicalGlyphRectangle()
    {
        byte[] bytes = Fixture(0, actualText: true);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        var glyph = Assert.Single(pages[0].Glyphs);
        Assert.Equal("Audit  trail", glyph.Value);
        var result = await DocumentOutput.SearchPdfTextAsync([.. bytes], "audit trail");
        var previous = await LegacyPdfOracle.SearchAsync([.. bytes], "audit trail", default);
        var oldHit = Assert.Single(Assert.Single(previous.Hits).Occurrences);
        var hit = Assert.Single(Assert.Single(result.Hits).Occurrences);
        Assert.Equal(oldHit.Preview, hit.Preview);
        var expected = Assert.Single(oldHit.Bounds);
        var actual = Assert.Single(hit.Bounds);
        Assert.Equal(expected.X, actual.X, 6);
        Assert.Equal(expected.Y, actual.Y, 6);
        Assert.Equal(expected.Width, actual.Width, 6);
        Assert.Equal(expected.Height, actual.Height, 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task MatchesLegacyBoundsInTheRotatedVisibleCrop(int rotation)
    {
        using var input = new MemoryStream(Fixture(0), writable: false);
        using var file = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        file.Pages[0].CropBox = new PdfRectangle(new XPoint(10, 5), new XPoint(408, 308));
        file.Pages[0].Rotate = rotation;
        using var output = new MemoryStream();
        file.Save(output, closeStream: false);
        byte[] bytes = output.ToArray();
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out _, default));
        var native = await DocumentOutput.SearchPdfTextAsync([.. bytes], "audit");
        var legacy = await LegacyPdfOracle.SearchAsync([.. bytes], "audit", default);
        var a = Assert.Single(Assert.Single(Assert.Single(native.Hits).Occurrences).Bounds);
        var b = Assert.Single(Assert.Single(Assert.Single(legacy.Hits).Occurrences).Bounds);
        Assert.Equal(b.X, a.X, 6);
        Assert.Equal(b.Y, a.Y, 6);
        Assert.Equal(b.Width, a.Width, 6);
        Assert.Equal(b.Height, a.Height, 6);
    }

    private static byte[] Fixture(int degrees, bool cut = false, bool actualText = false, string value = "Audit  trail")
    {
        string[] paths = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")]
            : ["/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf"];
        Assert.True(ManagedOpenTypeFace.TryOpen(File.ReadAllBytes(paths.First(File.Exists)), 0, out var face));
        var font = new NativePdfFont(face!);
        var document = new NativePdfWriter("Native search geometry");
        var page = document.AddPage(420, 320);
        page.Save();
        double left = cut ? 45 : 12;
        page.Clip(new NativePdfPath().MoveTo(left, 12).LineTo(400, 12).LineTo(400, 302).LineTo(left, 302).Close());
        if (degrees != 0)
            page.Transform(Matrix3x2.CreateRotation((float)(degrees * Math.PI / 180)) * Matrix3x2.CreateTranslation(170, 20));
        var glyphs = new List<NativePdfGlyph>();
        double x = 28;
        foreach (char letter in value)
        {
            bool joinControl = letter is '\u200C' or '\u200D';
            ushort id = face!.FindGlyph(joinControl ? ' ' : letter);
            glyphs.Add(new(id, x, 45, letter.ToString()));
            if (!joinControl) x += face.GetAdvance(id) * 15d / face.UnitsPerEm;
        }
        page.DrawGlyphRun(font, 15, glyphs.ToArray(), new(0, 0, 0), actualText ? value : null);
        page.Restore();
        document.AddPage(420, 320);
        using var output = new MemoryStream();
        document.Write(output);
        return output.ToArray();
    }
}
