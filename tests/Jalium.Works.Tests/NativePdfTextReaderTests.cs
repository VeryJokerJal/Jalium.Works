using System.Numerics;
using System.Text;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using Xunit;
using PdfFile = PdfSharp.Pdf.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfTextReaderTests
{
    [Fact]
    public async Task ReadsLiteralWhitespaceAndActualTextAcrossRotatedAndStraightLines()
    {
        var (face, font) = Font();
        var writer = new NativePdfWriter("Round trip");
        var page = writer.AddPage(320, 240);
        Draw("  Aβ  ", 20, 40);
        Draw(" literal", 70, 40);
        page.DrawImage(new(1, 1, [0, 0, 255, 120]), new(10, 53, 20, 20));
        page.Save();
        page.Transform(Matrix3x2.CreateRotation((float)(Math.PI / 2)) * Matrix3x2.CreateTranslation(210, 70));
        Draw("Rotated  ", 3, 14);
        Draw("row  ", 70, 14);
        Draw("second", 3, 40);
        page.Restore();
        page.DrawGlyphRun(font, 12, [new(face.FindGlyph('f'), 30, 200, "f")], new(0, 0, 0), "ﬁ  文🙂\u00a0");
        writer.AddPage(100, 100);

        using var file = new MemoryStream();
        writer.Write(file);
        byte[] bytes = file.ToArray();
        const string expected = "  Aβ   literal\nRotated  row  \nsecond\nﬁ  文🙂\u00a0";
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var extracted, default));
        Assert.Equal(expected, extracted);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 2, out var empty, default));
        Assert.Empty(empty);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => DocumentOutput.ReadPdfTextAsync([.. bytes], 3));

        void Draw(string text, double left, double baseline)
        {
            var glyphs = text.EnumerateRunes().Select((rune, index) =>
                new NativePdfGlyph(face.FindGlyph(rune.Value), left + 6 * index, baseline, rune.ToString())).ToArray();
            page.DrawGlyphRun(font, 12, glyphs, new(0, 0, 0));
        }
    }

    [Fact]
    public async Task ReadsTextlessPagesWithDashPatterns()
    {
        byte[] dashed = WithDashPattern("[2 1] 0 d");
        Assert.True(NativePdfStructure.TryReadUnencrypted(dashed, out _));
        Assert.True(NativePdfStructure.TryReadPageText(dashed, 1, out var text, default));
        Assert.Empty(text);
        Assert.True(NativePdfStructure.TryReadSearchPages(dashed, 1, out var pages, default));
        Assert.Empty(Assert.Single(pages).Glyphs);
        Assert.Empty(await DocumentOutput.ReadPdfTextAsync([.. dashed], 1));
        Assert.False(NativePdfStructure.TryReadPageText(WithDashPattern("[0 0] 0 d"), 1, out _, default));
    }

    [Theory]
    [InlineData("")]
    [InlineData("synthetic-reader-password")]
    public async Task RequiresAuthorizationBeforeReadingProtectedText(string password)
    {
        using var pdf = new PdfFile();
        pdf.AddPage();
        pdf.SecuritySettings.UserPassword = password;
        pdf.SecuritySettings.OwnerPassword = "synthetic-owner-password";
        pdf.SecuritySettings.PermitExtractContent = false;
        using var output = new MemoryStream();
        pdf.Save(output, false);
        byte[] secured = output.ToArray();
        Assert.False(NativePdfStructure.TryReadPageText(secured, 1, out _, default));
        var access = await Assert.ThrowsAsync<PdfAccessException>(() => DocumentOutput.ReadPdfTextAsync([.. secured], 1));
        Assert.Equal(PdfAccessError.PasswordRequired, access.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ReadsType3GlyphsAndTheirDeclaredGeometry(bool emptyMap, bool marked)
    {
        byte[] bytes = WithType3Glyph(emptyMap, marked);
        bool readable = marked || !emptyMap;
        Assert.Equal(readable, NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal(readable, NativePdfStructure.TryReadSearchPages(bytes, 1, out var pages, default));
        if (!readable) return;

        string expected = marked ? "文🙂" : "文";
        Assert.Equal(expected, text);
        var glyph = Assert.Single(Assert.Single(pages).Glyphs);
        Assert.Equal(expected, glyph.Value);
        Assert.Equal(new(30, 170), glyph.Start);
        Assert.Equal(new(50, 170), glyph.End);
        Assert.Equal(new NativePdfBox(32, 168, 48, 186), glyph.Ink);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        var found = await DocumentOutput.SearchPdfTextAsync([.. bytes], expected);
        var bounds = Assert.Single(Assert.Single(Assert.Single(found.Hits).Occurrences).Bounds);
        Assert.Equal(32d / 320, bounds.X, 8);
        Assert.Equal(54d / 240, bounds.Y, 8);
        Assert.Equal(16d / 320, bounds.Width, 8);
        Assert.Equal(18d / 240, bounds.Height, 8);
    }

    private static byte[] WithDashPattern(string pattern)
    {
        using var output = new MemoryStream();
        var writer = new NativePdfObjects(output, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve(), content = writer.Reserve(), info = writer.Reserve();
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 320 240] /Resources << >> /Contents {content} 0 R >>");
        writer.Stream(content, "", Encoding.ASCII.GetBytes($"{pattern}\n10 10 100 100 re S\n"));
        writer.Object(info, "<< /Title (Test fixture) >>");
        writer.Finish(catalog, info);
        return output.ToArray();
    }

    private static byte[] WithType3Glyph(bool emptyMap, bool marked)
    {
        using var output = new MemoryStream();
        var writer = new NativePdfObjects(output, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve(), content = writer.Reserve();
        int info = writer.Reserve(), font = writer.Reserve(), procedure = writer.Reserve(), unicode = writer.Reserve();
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 320 240] " +
            $"/Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R >>");
        writer.Object(font, "<< /Type /Font /Subtype /Type3 /FontMatrix [.001 0 0 -.001 0 0] /FontBBox [100 -800 900 100] " +
            $"/CharProcs << /g0 {procedure} 0 R >> /Encoding << /Type /Encoding /Differences [0 /g0] >> " +
            $"/FirstChar 0 /LastChar 0 /Widths [1000] /Resources << >> /ToUnicode {unicode} 0 R >>");
        writer.Stream(procedure, "", "1000 0 100 -800 900 100 d1\n100 -800 800 900 re f\n"u8);
        string map = "1 begincodespacerange\n<00> <ff>\nendcodespacerange\n" +
            (emptyMap ? "" : "1 beginbfchar\n<00> <6587>\nendbfchar\n");
        writer.Stream(unicode, "", Encoding.ASCII.GetBytes(NativePdfExternalTextTests.CMap("Type3Fixture", 2, map)));
        string show = marked ? "/Span << /ActualText <FEFF6587D83DDE42> >> BDC <00> Tj EMC" : "<00> Tj";
        writer.Stream(content, "", Encoding.ASCII.GetBytes($"BT /F1 20 Tf 30 170 Td {show} ET\n"));
        writer.Object(info, "<< /Title (Type 3 fixture) >>");
        writer.Finish(catalog, info);
        return output.ToArray();
    }

    private static (ManagedOpenTypeFace Face, NativePdfFont Font) Font()
    {
        string[] paths = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")]
            : ["/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf"];
        Assert.True(ManagedOpenTypeFace.TryOpen(File.ReadAllBytes(paths.First(File.Exists)), 0, out var face));
        return (face!, new NativePdfFont(face!));
    }
}
