using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class ComplexTextLayoutTests
{
    private const float Points = 24;

    [Fact]
    public async Task MixedDirectionPdfKeepsLogicalTextAndPositionsDigitsAndLettersVisually()
    {
        using var face = FindFont("سلامסוף", "Segoe UI", "DejaVu Sans", "Arial");
        var format = new TextFormat(face.FamilyName, Points);
        var snapshot = Snapshot(460, new TextRun("ABC ", format), new TextRun("سلام", format with { Color = "#CC2034" }),
            new TextRun(" 123 ١٢٣ ", format with { Color = "#2545CD" }), new TextRun("סוף Z", format));
        const string logical = "ABC سلام 123 ١٢٣ סוף Z";
        var artifact = await DocumentOutput.RenderPdfAsync(snapshot, "Bidirectional scripts");
        using var pdf = PdfFile.Open(artifact.Bytes, new ParsingOptions { UseActualText = true });
        var letters = pdf.GetPage(1).Letters;
        Assert.Equal(logical, string.Concat(letters.Select(letter => letter.Value)));
        Assert.True(X('س') > X('م'));
        Assert.True(X('ס') > X('ף'));
        Assert.True(X('1') < X('2') && X('2') < X('3'));
        Assert.True(X('١') < X('٢') && X('٢') < X('٣'));
        Assert.True(X('A') < X('ף') && X('س') < X('Z'));
        var extracted = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.CreateRange(artifact.Bytes), 1);
        Assert.Equal(logical, extracted.Trim());
        Assert.Single(await DocumentOutput.FindPdfAsync(ImmutableArray.CreateRange(artifact.Bytes), "سلام"));

        using var stream = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, stream, new PngPageOptions(Dpi: 144));
        using var bitmap = SKBitmap.Decode(stream.ToArray());
        var arabic = ColorBounds(bitmap, pixel => pixel.Red > pixel.Blue + 80 && pixel.Red > pixel.Green + 80);
        var numeric = ColorBounds(bitmap, pixel => pixel.Blue > pixel.Red + 80 && pixel.Blue > pixel.Green + 80);
        Assert.True(numeric.Right < arabic.Left);
        Assert.InRange(arabic.Left / 2.0, X('م') - 2, X('م') + 4);
        Assert.InRange(numeric.Left / 2.0, Math.Min(X('1'), X('١')) - 2, Math.Min(X('1'), X('١')) + 5);

        double X(char character) => Assert.Single(letters, letter => letter.Value.Contains(character)).StartBaseLine.X;
    }

    [Fact]
    public async Task ArabicContextChangesInkAndWrappedLinesRetainDigitOrder()
    {
        using var face = FindFont("سلام", "Segoe UI", "DejaVu Sans", "Arial");
        using var font = new SKFont(face, Points);
        var style = new TextFormat(face.FamilyName, Points);
        string phrase = "سلام 123 سلام 123 سلام 123";
        float width = font.MeasureText("سلام 123") + 13;
        var artifact = await DocumentOutput.RenderPdfAsync(Snapshot(width, new TextRun(phrase, style)), "Arabic line wraps");
        using var pdf = PdfFile.Open(artifact.Bytes, new ParsingOptions { UseActualText = true });
        var lines = pdf.GetPage(1).Letters.GroupBy(letter => Math.Round(letter.StartBaseLine.Y, 2)).ToArray();
        Assert.Equal(3, lines.Length);
        foreach (var line in lines)
        {
            Assert.Equal("سلام 123", string.Concat(line.Select(letter => letter.Value)).Trim());
            double firstDigit = Assert.Single(line, letter => letter.Value == "1").StartBaseLine.X;
            double lastDigit = Assert.Single(line, letter => letter.Value == "3").StartBaseLine.X;
            Assert.True(firstDigit < lastDigit);
            Assert.True(lastDigit < Assert.Single(line, letter => letter.Value.Contains('م')).StartBaseLine.X);
        }

        string isolated = "س\u200Cل\u200Cا\u200Cم";
        using var joined = await Image(Snapshot(300, new TextRun("سلام", style with { Color = "#CC2034" })));
        using var separate = await Image(Snapshot(300, new TextRun(isolated, style with { Color = "#CC2034" })));
        static bool Ink(SKColor pixel) => pixel.Red > pixel.Green + 80;
        var joinedBounds = ColorBounds(joined, Ink);
        var separateBounds = ColorBounds(separate, Ink);
        Assert.True(separateBounds.Right - separateBounds.Left > joinedBounds.Right - joinedBounds.Left + 6);

        static async Task<SKBitmap> Image(DocumentSnapshot document)
        {
            using var output = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(document, output, new PngPageOptions(Dpi: 144));
            return SKBitmap.Decode(output.ToArray());
        }
    }

    [Fact]
    public async Task IndicClustersAreSearchableAsTheirOriginalUnicode()
    {
        using var face = FindFont("किक्ष", "Nirmala UI", "Mangal", "Noto Sans Devanagari", "Lohit Devanagari");
        var style = new TextFormat(face.FamilyName, Points);
        const string phrase = "ABC कि क्ष Z";
        var artifact = await DocumentOutput.RenderPdfAsync(Snapshot(340, new TextRun(phrase, style)), "Indic clusters");
        using var pdf = PdfFile.Open(artifact.Bytes, new ParsingOptions { UseActualText = true });
        IReadOnlyList<Letter> letters = pdf.GetPage(1).Letters;
        Assert.Equal(phrase, string.Concat(letters.Select(letter => letter.Value)));
        Assert.Contains(letters, letter => letter.Value == "कि");
        Assert.Contains(letters, letter => letter.Value == "क्ष");
        Assert.Single(await DocumentOutput.FindPdfAsync(ImmutableArray.CreateRange(artifact.Bytes), "कि क्ष"));
    }

    [Fact]
    public async Task MarkedArabicAndHebrewOnOneLineKeepDistinctLogicalCharactersAndVisualOrder()
    {
        const string arabic = "بِسْمِ";
        const string hebrew = "\u05E9\u05B8\u05C1\u05DC\u05D5\u05B9\u05DD";
        string logical = $"{arabic} {hebrew}";
        using var face = FindFont(arabic + hebrew, "Arial", "DejaVu Sans", "Segoe UI");
        var snapshot = Snapshot(380, new TextRun(logical, new TextFormat(face.FamilyName, Points)));
        var artifact = await DocumentOutput.RenderPdfAsync(snapshot, "Marked right-to-left text");
        var bytes = ImmutableArray.CreateRange(artifact.Bytes);
        using var pdf = PdfFile.Open(artifact.Bytes, new ParsingOptions { UseActualText = true });
        var letters = pdf.GetPage(1).Letters;

        Assert.Equal(logical, string.Concat(letters.Select(letter => letter.Value)));
        Assert.Equal(logical, (await DocumentOutput.ReadPdfTextAsync(bytes, 1)).Trim());
        Assert.Single(await DocumentOutput.FindPdfAsync(bytes, arabic));
        Assert.Single(await DocumentOutput.FindPdfAsync(bytes, hebrew));
        var firstArabic = Assert.Single(letters, letter => letter.Value.Contains('\u0628'));
        var firstHebrew = Assert.Single(letters, letter => letter.Value.Contains('\u05E9'));
        Assert.True(firstHebrew.StartBaseLine.X < firstArabic.StartBaseLine.X);
    }

    [Fact]
    public async Task RtlParenthesesAreMirroredWithoutChangingTheirLogicalText()
    {
        using var face = FindFont("سلامب()", "Segoe UI", "DejaVu Sans", "Arial");
        var style = new TextFormat(face.FamilyName, Points);
        var snapshot = Snapshot(300, new TextRun("سلام ", style), new TextRun("(", style with { Color = "#CC2034" }),
            new TextRun("ب)", style));
        var artifact = await DocumentOutput.RenderPdfAsync(snapshot, "Mirrored punctuation");
        using var pdf = PdfFile.Open(artifact.Bytes, new ParsingOptions { UseActualText = true });
        var letters = pdf.GetPage(1).Letters;
        Assert.Equal("سلام (ب)", string.Concat(letters.Select(letter => letter.Value)));
        Assert.True(X(')') < X('ب') && X('ب') < X('('));

        using var stream = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, stream, new PngPageOptions(Dpi: 144));
        using var bitmap = SKBitmap.Decode(stream.ToArray());
        var rows = new List<double>();
        for (int y = 0; y < bitmap.Height; y++)
        {
            var pixels = Enumerable.Range(0, bitmap.Width).Where(x =>
            {
                var pixel = bitmap.GetPixel(x, y);
                return pixel.Red > pixel.Green + 80;
            }).ToArray();
            if (pixels.Length > 0) rows.Add(pixels.Average());
        }
        Assert.True(rows[rows.Count / 2] > (rows[0] + rows[^1]) / 2 + 2);

        double X(char character) => Assert.Single(letters, letter => letter.Value.Contains(character)).StartBaseLine.X;
    }

    private static SKTypeface FindFont(string characters, params string[] names)
    {
        foreach (string family in names)
        {
            if (SKFontManager.Default.MatchFamily(family, SKFontStyle.Normal) is not { } face) continue;
            using var font = new SKFont(face, Points);
            if (font.ContainsGlyphs(characters)) return face;
            if (face != SKTypeface.Default) face.Dispose();
        }
        throw new InvalidOperationException("The complex text fixtures require system fonts for the tested scripts.");
    }

    private static DocumentSnapshot Snapshot(float measure, params TextRun[] runs)
    {
        var model = new TextDocument(Guid.NewGuid(), [new TextParagraph(Guid.NewGuid(), [.. runs])],
            new PageSetup(measure + 48, 205, 24, 24, 24, 24));
        return DocumentSession.FromDocument(model).Snapshot;
    }

    private static (int Left, int Right) ColorBounds(SKBitmap bitmap, Func<SKColor, bool> filter)
    {
        int left = bitmap.Width, right = -1;
        for (int y = 0; y < bitmap.Height; y++)
        for (int x = 0; x < bitmap.Width; x++)
        {
            if (!filter(bitmap.GetPixel(x, y))) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
        }
        Assert.True(right > left);
        return (left, right);
    }
}
