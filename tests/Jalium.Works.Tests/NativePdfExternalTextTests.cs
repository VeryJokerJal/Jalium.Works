using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Jalium.Works.Output;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

[CollectionDefinition("PDFsharp font fixtures", DisableParallelization = true)]
public sealed class PdfSharpFontFixtureCollection;

[Collection("PDFsharp font fixtures")]
public sealed class NativePdfExternalTextTests
{
    [Theory]
    [InlineData(PdfFontEncoding.WinAnsi, false)]
    [InlineData(PdfFontEncoding.WinAnsi, true)]
    [InlineData(PdfFontEncoding.Unicode, false)]
    [InlineData(PdfFontEncoding.Unicode, true)]
    public async Task ReadsAuthenticPdfSharpTextWithTheSameLineOrderAndWhitespace(PdfFontEncoding encoding, bool compressed)
    {
        var bytes = CreatePdfSharpFile(compressed, encoding);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var native, default));
        using var prior = PdfFile.Open(bytes);
        var expected = ContentOrderTextExtractor.GetText(prior.GetPage(1));
        Assert.Equal("Café costs €12.50" + Environment.NewLine + "North  team (draft).", expected);
        Assert.Equal(expected, native);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        AssertGlyphs(prior.GetPage(1), Assert.Single(pages));
        var found = await DocumentOutput.SearchPdfTextAsync([.. bytes], "North team");
        var legacySearch = await LegacyPdfOracle.SearchAsync([.. bytes], "North team", default);
        var actualHit = Assert.Single(Assert.Single(found.Hits).Occurrences);
        var expectedHit = Assert.Single(Assert.Single(legacySearch.Hits).Occurrences);
        Assert.Equal(expectedHit.Preview, actualHit.Preview);
        Assert.Equal(expectedHit.Bounds.Length, actualHit.Bounds.Length);
        for (int index = 0; index < actualHit.Bounds.Length; index++)
        {
            Assert.Equal(expectedHit.Bounds[index].X, actualHit.Bounds[index].X, 6);
            Assert.Equal(expectedHit.Bounds[index].Y, actualHit.Bounds[index].Y, 6);
            Assert.Equal(expectedHit.Bounds[index].Width, actualHit.Bounds[index].Width, 6);
            Assert.Equal(expectedHit.Bounds[index].Height, actualHit.Bounds[index].Height, 6);
        }
    }

    [Fact]
    public async Task AppliesTextStateOffsetsAcrossContentStreamsAndUsesExplicitSingleByteCMap()
    {
        byte[] bytes = Fixture();
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var actual, default));
        using var legacy = PdfFile.Open(bytes);
        string expected = ContentOrderTextExtractor.GetText(legacy.GetPage(1));
        Assert.Contains("ΩΒ", expected);
        Assert.Contains("ﬁé", expected);
        Assert.Contains("line (A)", expected);
        Assert.Contains("Hex offset", expected);
        Assert.Equal(expected, actual);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out _, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsWinAnsiType1PageTextWithTheSameTextAndSpacing(bool explicitWidths)
    {
        byte[] bytes = Type1Fixture(explicitWidths);
        using var legacy = PdfFile.Open(bytes);
        string expected = ContentOrderTextExtractor.GetText(legacy.GetPage(1));
        Assert.Equal("Café €75" + Environment.NewLine + "North team", expected);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var native, default));
        Assert.Equal(expected, native);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.Equal(!explicitWidths, NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        if (!explicitWidths) AssertGlyphs(legacy.GetPage(1), Assert.Single(pages));
    }

    [Fact]
    public void ReadsSimpleDifferencesWithTheExistingType1Advance()
    {
        byte[] bytes = Type1Fixture(explicitWidths: false, "/Differences [78 /X]");
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        using var reader = PdfFile.Open(bytes);
        var expected = ContentOrderTextExtractor.GetText(reader.GetPage(1));
        Assert.Contains("Xorth", expected);
        Assert.Equal(expected, text);
    }

    [Theory]
    [InlineData("/MacRomanEncoding", "Café ¤ ﬁ ﬂ —", "¤")]
    [InlineData("<< /Type /Encoding /BaseEncoding /MacRomanEncoding /Differences [219 /Euro 222 /Eacute /oe] >>", "Café € É œ —", "€")]
    public async Task ReadsPdfMacRomanCurrencyAndSupportedDifferencesWithExactSearchGeometry(string encoding,
        string expected, string query)
    {
        byte[] bytes = Type1Fixture(explicitWidths: false, fontName: "Times-BoldItalic", encoding: "/Encoding " + encoding,
            textProgram: """BT /F1 12 Tf 30 150 Td (Caf\216 \333 \336 \337 \321) Tj ET""");
        using var legacy = PdfFile.Open(bytes);
        Assert.Equal(expected, ContentOrderTextExtractor.GetText(legacy.GetPage(1)));
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal(expected, text);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        AssertGlyphs(legacy.GetPage(1), Assert.Single(pages));
        var found = await DocumentOutput.SearchPdfTextAsync([.. bytes], query);
        var prior = await LegacyPdfOracle.SearchAsync([.. bytes], query, default);
        var actual = Assert.Single(Assert.Single(Assert.Single(found.Hits).Occurrences).Bounds);
        var old = Assert.Single(Assert.Single(Assert.Single(prior.Hits).Occurrences).Bounds);
        Assert.Equal(old.X, actual.X, 8);
        Assert.Equal(old.Y, actual.Y, 8);
        Assert.Equal(old.Width, actual.Width, 8);
        Assert.Equal(old.Height, actual.Height, 8);
    }

    [Theory]
    [InlineData("[78 /uni0058]")]
    [InlineData("[255 /A /B]")]
    [InlineData("[78 /X 78 /Y]")]
    [InlineData("[32 /A]")]
    [InlineData("[78]")]
    public void MalformedOrCustomDifferencesStayOnCompatibility(string array)
    {
        byte[] bytes = Type1Fixture(explicitWidths: false, "/Differences " + array, fontName: "Helvetica");
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out _, default));
    }

    [Theory]
    [InlineData("Courier", "")]
    [InlineData("Courier-Bold", "/Encoding << /Type /Encoding >>")]
    [InlineData("Courier-Oblique", "")]
    [InlineData("Courier-BoldOblique", "")]
    public async Task ReadsImplicitStandardEncodingOfCourierFonts(string fontName, string encoding)
    {
        byte[] bytes = Type1Fixture(explicitWidths: false, fontName: fontName, encoding: encoding,
            textProgram: """BT /F1 12 Tf 18 TL 30 150 Td (`Nora' \244 \256 \372) Tj T* [(North) -600 (team)] TJ ET""");
        using var legacy = PdfFile.Open(bytes);
        string expected = ContentOrderTextExtractor.GetText(legacy.GetPage(1));
        Assert.Equal("‘Nora’ ⁄ ﬁ œ" + Environment.NewLine + "North team", expected);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var native, default));
        Assert.Equal(expected, native);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        AssertGlyphs(legacy.GetPage(1), Assert.Single(pages));
    }

    [Theory]
    [InlineData("Helvetica", "")]
    [InlineData("Helvetica-Bold", "/Encoding /WinAnsiEncoding")]
    [InlineData("Helvetica-Oblique", "/Encoding /WinAnsiEncoding")]
    [InlineData("Helvetica-BoldOblique", "")]
    [InlineData("Times-Roman", "/Encoding /WinAnsiEncoding")]
    [InlineData("Times-Bold", "")]
    [InlineData("Times-Italic", "")]
    [InlineData("Times-BoldItalic", "/Encoding /WinAnsiEncoding")]
    public async Task ReadsBase14WithProportionalAdvancesBetweenAbsoluteTextPositions(string fontName, string encoding)
    {
        string mapped = encoding.Length == 0 ? """(`Nora' \256 \372)""" : """(Caf\351 \20075)""";
        byte[] bytes = Type1Fixture(explicitWidths: false, fontName: fontName, encoding: encoding,
            textProgram: $"BT /F1 12 Tf 30 150 Td (WIDE) Tj 1 0 0 1 62 150 Tm (team) Tj " +
                $"1 0 0 1 30 120 Tm {mapped} Tj ET");
        using var legacy = PdfFile.Open(bytes);
        string expected = ContentOrderTextExtractor.GetText(legacy.GetPage(1));
        Assert.StartsWith("WIDEteam" + Environment.NewLine, expected);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var native, default));
        Assert.Equal(expected, native);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        AssertGlyphs(legacy.GetPage(1), Assert.Single(pages));
        var found = await DocumentOutput.SearchPdfTextAsync([.. bytes], "WIDEteam");
        var prior = await LegacyPdfOracle.SearchAsync([.. bytes], "WIDEteam", default);
        var actual = Assert.Single(Assert.Single(found.Hits).Occurrences);
        var expectedHit = Assert.Single(Assert.Single(prior.Hits).Occurrences);
        Assert.Equal(expectedHit.Preview, actual.Preview);
        var expectedBounds = Assert.Single(expectedHit.Bounds);
        var actualBounds = Assert.Single(actual.Bounds);
        Assert.Equal(expectedBounds.X, actualBounds.X, 6);
        Assert.Equal(expectedBounds.Y, actualBounds.Y, 6);
        Assert.Equal(expectedBounds.Width, actualBounds.Width, 6);
        Assert.Equal(expectedBounds.Height, actualBounds.Height, 6);
    }

    [Theory]
    [InlineData("Symbol", "")]
    [InlineData("ZapfDingbats", "")]
    [InlineData("CustomerFont", "")]
    [InlineData("Helvetica", "")]
    [InlineData("Courier", "")]
    [InlineData("Courier", "/Encoding << /Differences [78 /X] >>")]
    public void OtherType1BuiltInEncodingsRemainOnCompatibility(string fontName, string encoding)
    {
        byte[] bytes = Type1Fixture(explicitWidths: true, fontName: fontName, encoding: encoding,
            textProgram: "BT /F1 12 Tf 30 150 Td (North team) Tj ET");
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
    }

    private static byte[] Type1Fixture(bool explicitWidths, string differences = "", string fontName = "Courier",
        string? encoding = null, string? textProgram = null)
    {
        using var output = new MemoryStream();
        var writer = new NativePdfObjects(output, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve();
        int content = writer.Reserve(), font = writer.Reserve();
        int descriptor = explicitWidths ? writer.Reserve() : 0;
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 250 200] " +
            $"/Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R >>");
        string widths = explicitWidths ? "/FirstChar 32 /LastChar 251 /Widths [" +
            string.Join(' ', Enumerable.Repeat("600", 220)) + $"] /FontDescriptor {descriptor} 0 R" : "";
        encoding ??= $"/Encoding << /Type /Encoding /BaseEncoding /WinAnsiEncoding {differences} >>";
        writer.Object(font, $"<< /Type /Font /Subtype /Type1 /BaseFont /{fontName} {encoding} {widths} >>");
        if (explicitWidths)
            writer.Object(descriptor, $"<< /Type /FontDescriptor /FontName /{fontName} /Flags 32 /FontBBox [-23 -250 715 805] " +
                "/ItalicAngle 0 /Ascent 629 /Descent -157 /CapHeight 562 /StemV 51 /MissingWidth 600 >>");
        textProgram ??= """BT /F1 12 Tf 18 TL 30 150 Td (Caf\351 \20075) Tj T* [(North) -600 (team)] TJ ET""";
        writer.Stream(content, "", Encoding.ASCII.GetBytes(textProgram));
        writer.Finish(catalog, 0);
        return output.ToArray();
    }

    [Fact]
    public void TextStateSpacingAndRiseKeepExactEmbeddedSimpleFontInk()
    {
        byte[] bytes = Fixture(withMappedCharacters: false);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var native, default));
        using var prior = PdfFile.Open(bytes);
        AssertGlyphs(prior.GetPage(1), Assert.Single(native));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SymbolicTrueTypeCodesPreserveLogicalTextAndPhysicalGlyphs(bool appleSignature)
    {
        byte[] bytes = MacSymbolFixture(appleSignature);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal("AV A", text);
        Assert.Equal(text, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 1, out var pages, default));
        using var oracle = PdfFile.Open(bytes);
        AssertGlyphs(oracle.GetPage(1), Assert.Single(pages));
        var match = Assert.Single((await DocumentOutput.SearchPdfTextAsync([.. bytes], "AV")).Hits);
        Assert.Single(Assert.Single(match.Occurrences).Bounds);
    }

    private static byte[] MacSymbolFixture(bool appleSignature)
    {
        byte[] sfnt = new FixtureFontResolver().GetFont("fixture-font");
        Assert.True(ManagedOpenTypeFace.TryOpen(sfnt, 0, out var original));
        ushort[] glyphs = "AV ".Select(letter => original.FindGlyph(letter)).ToArray();
        Assert.All(glyphs, glyph => Assert.InRange(glyph, 1, byte.MaxValue));
        if (appleSignature) "true"u8.CopyTo(sfnt);
        int tableCount = BinaryPrimitives.ReadUInt16BigEndian(sfnt.AsSpan(4));
        for (int record = 12; record < 12 + tableCount * 16; record += 16)
        {
            if (!sfnt.AsSpan(record, 4).SequenceEqual("cmap"u8)) continue;
            const int cmapLength = 12 + 262;
            int offset = BinaryPrimitives.ReadInt32BigEndian(sfnt.AsSpan(record + 8));
            Assert.True(BinaryPrimitives.ReadInt32BigEndian(sfnt.AsSpan(record + 12)) >= cmapLength);
            BinaryPrimitives.WriteInt32BigEndian(sfnt.AsSpan(record + 12), cmapLength);
            var cmap = sfnt.AsSpan(offset, cmapLength);
            cmap.Clear();
            BinaryPrimitives.WriteUInt16BigEndian(cmap[2..], 1);
            BinaryPrimitives.WriteUInt16BigEndian(cmap[4..], 1);
            BinaryPrimitives.WriteInt32BigEndian(cmap[8..], 12);
            BinaryPrimitives.WriteUInt16BigEndian(cmap[14..], 262);
            for (int index = 0; index < glyphs.Length; index++) cmap[19 + index] = (byte)glyphs[index];
            break;
        }

        using var output = new MemoryStream();
        var pdf = new NativePdfObjects(output, default);
        int catalog = pdf.Reserve(), pages = pdf.Reserve(), page = pdf.Reserve(), content = pdf.Reserve();
        int font = pdf.Reserve(), descriptor = pdf.Reserve(), embedded = pdf.Reserve(), unicode = pdf.Reserve();
        pdf.Begin();
        pdf.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] /Resources << /Font << /F1 {font} 0 R >> >> >>");
        pdf.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 250 200] /Contents {content} 0 R >>");
        pdf.Object(font, $"<< /Type /Font /Subtype /TrueType /BaseFont /FixtureSymbol /FontDescriptor {descriptor} 0 R " +
            $"/FirstChar 1 /LastChar 3 /Widths [700 700 280] /ToUnicode {unicode} 0 R >>");
        pdf.Object(descriptor, $"<< /Type /FontDescriptor /FontName /FixtureSymbol /Flags 4 /FontBBox [-100 -300 1200 900] " +
            $"/Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /ItalicAngle 0 /FontFile2 {embedded} 0 R >>");
        pdf.Stream(embedded, $"/Length1 {sfnt.Length}", sfnt);
        pdf.Stream(content, "", "BT /F1 12 Tf 20 160 Td [<0102> -12 <0301>] TJ ET"u8);
        pdf.Stream(unicode, "", """
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def
            /CMapName /Adobe-Identity-UCS def
            /CMapType 2 def
            1 begincodespacerange
            <00> <FF>
            endcodespacerange
            3 beginbfchar
            <01> <0041>
            <02> <0056>
            <03> <0020>
            endbfchar
            endcmap
            CMapName currentdict /CMap defineresource pop
            end
            end
            """u8);
        pdf.Finish(catalog, 0);
        return output.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppliesCompositeRangesExplicitWidthsAndTextArrayOffsets(bool compressed)
    {
        byte[] bytes = CompositeFixture(compressed ? Compress : null);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal("ABCD", text);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        var glyphs = Assert.Single(pages).Glyphs.ToArray();
        Assert.Equal(new[] { "A", "B", "C", "D" }, glyphs.Select(glyph => glyph.Value));
        Assert.Equal(new[] { 15d, 22.2, 30.24, 39.24 }, glyphs.Select(glyph => Math.Round(glyph.Start.X, 2)));
        Assert.Equal(new[] { 22.2, 31.2, 39.24, 50.04 }, glyphs.Select(glyph => Math.Round(glyph.End.X, 2)));
        Assert.All(glyphs, glyph => Assert.Equal(170, glyph.Start.Y));
        Assert.Equal("ABCD", await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        var found = await DocumentOutput.SearchPdfTextAsync([.. bytes], "bcd");
        Assert.Single(Assert.Single(Assert.Single(found.Hits).Occurrences).Bounds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsAnInvalidAdlerTrailerOrAnUnfinishedDeflateStream(bool truncated)
    {
        byte[] bytes = CompositeFixture(input =>
        {
            byte[] encoded = Compress(input);
            if (truncated) return encoded[..^5];
            encoded[^1] ^= 1;
            return encoded;
        });
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out _, default));
    }

    [Fact]
    public void NumericTextArrayRequiresASelectedFont()
    {
        byte[] bytes = CompositeFixture(textProgram: "BT [-104] TJ ET");
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out _, default));
    }

    internal static void AssertGlyphs(UglyToad.PdfPig.Content.Page original, NativePdfTextSearchPage native)
    {
        var letters = original.Letters;
        var glyphs = native.Glyphs.ToArray();
        Assert.Equal(letters.Select(letter => letter.Value), glyphs.Select(glyph => glyph.Value));
        for (int index = 0; index < glyphs.Length; index++)
        {
            var letter = letters[index];
            var glyph = glyphs[index];
            WithinTolerance(letter.StartBaseLine.X, glyph.Start.X);
            WithinTolerance(letter.StartBaseLine.Y, glyph.Start.Y);
            WithinTolerance(letter.EndBaseLine.X, glyph.End.X);
            WithinTolerance(letter.EndBaseLine.Y, glyph.End.Y);
            WithinTolerance(letter.PointSize, glyph.PointSize);
            if (string.IsNullOrWhiteSpace(glyph.Value)) continue;
            var ink = Assert.IsType<NativePdfBox>(glyph.Ink);
            var shape = letter.BoundingBox;
            var corners = new[] { shape.BottomLeft, shape.BottomRight, shape.TopRight, shape.TopLeft };
            WithinTolerance(corners.Min(point => point.X), ink.Left);
            WithinTolerance(corners.Min(point => point.Y), ink.Bottom);
            WithinTolerance(corners.Max(point => point.X), ink.Right);
            WithinTolerance(corners.Max(point => point.Y), ink.Top);
        }

        static void WithinTolerance(double expected, double actual) =>
            Assert.InRange(Math.Abs(expected - actual), 0, 0.000001);
    }

    internal static byte[] CreatePdfSharpFile(bool compressed = false, PdfFontEncoding encoding = PdfFontEncoding.WinAnsi)
    {
        GlobalFontSettings.ResetFontManagement();
        try
        {
            GlobalFontSettings.FontResolver = new FixtureFontResolver();
            using var document = new PdfDocument();
            document.Options.CompressContentStreams = compressed;
            document.Options.NoCompression = !compressed;
            var page = document.AddPage();
            using (var canvas = XGraphics.FromPdfPage(page))
            {
                var font = new XFont("Fixture regular", 12, XFontStyleEx.Regular, new XPdfFontOptions(encoding));
                canvas.DrawString("Café costs €12.50", font, XBrushes.Black, new XPoint(48, 72));
                canvas.DrawString("North  team (draft).", font, XBrushes.Black, new XPoint(48, 106));
            }
            using var result = new MemoryStream();
            document.Save(result, closeStream: false);
            return result.ToArray();
        }
        finally { GlobalFontSettings.ResetFontManagement(); }
    }

    private static byte[] Fixture(bool withMappedCharacters = true)
    {
        using var result = new MemoryStream();
        var writer = new NativePdfObjects(result, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve();
        int first = writer.Reserve(), second = writer.Reserve(), font = writer.Reserve(), widths = writer.Reserve();
        int cmap = writer.Reserve(), descriptor = writer.Reserve(), info = writer.Reserve();
        int embeddedFont = withMappedCharacters ? 0 : writer.Reserve();
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] /Resources << /Font << /F1 {font} 0 R >> >> >>");
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 200 200] /Contents [{first} 0 R {second} 0 R] >>");
        writer.Object(font, $"<< /Type /Font /Subtype /TrueType /BaseFont /CourierNew /Encoding /WinAnsiEncoding " +
            $"/FirstChar 32 /LastChar 255 /Widths {widths} 0 R /FontDescriptor {descriptor} 0 R" +
            (withMappedCharacters ? $" /ToUnicode {cmap} 0 R >>" : " >>"));
        writer.Object(widths, "[" + string.Join(' ', Enumerable.Repeat("500", 224)) + "]");
        writer.Object(descriptor, "<< /Type /FontDescriptor /FontName /CourierNew /Flags 32 /FontBBox [0 -250 1100 850] " +
            "/ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 750 /StemV 70 /MissingWidth 500" +
            (embeddedFont == 0 ? " >>" : $" /FontFile2 {embeddedFont} 0 R >>"));
        if (embeddedFont != 0)
        {
            byte[] face = new FixtureFontResolver().GetFont("fixture-font");
            writer.Stream(embeddedFont, $"/Length1 {face.Length}", face);
        }
        writer.Stream(cmap, "", """
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def
            /CMapName /ExternalFixture def
            /CMapType 2 def
            1 begincodespacerange
            <00> <ff>
            endcodespacerange
            1 beginbfchar
            <7e> <03a9>
            endbfchar
            2 beginbfrange
            <7b> <7c> <0391>
            <5b> <5c> [<fb01> <00e9>]
            endbfrange
            endcmap
            CMapName currentdict /CMap defineresource pop
            end
            end
            """u8);
        writer.Stream(first, "", """
            q
            0 g
            BT
            /F1 12 Tf
            15 170 Td
            0.12 Tc
            3 Tw
            80 Tz
            15 TL
            (~|) Tj
            <5b5c> Tj
            T*
            2 Ts
            (line \050A\)) Tj
            """u8);
        writer.Stream(second, "", """
            0 -20 TD
            0 Ts
            [(Hex) -400 <6f6666736574>] TJ
            (Next) '
            2 0.25 (Final  value) "
            ET
            Q
            """u8);
        writer.Object(info, "<< /Title (External text states) >>");
        writer.Finish(catalog, info);
        return result.ToArray();
    }

    [Fact]
    public async Task ReadsMixedLengthCompositeCodesWithCidWidthsAndTrueTypeGlyphIds()
    {
        const string codespaces = """
            4 begincodespacerange
            <20> <7F>
            <8140> <82FC>
            <900100> <9001FF>
            <E0000000> <E00000FF>
            endcodespacerange
            """;
        string encoding = CMap("ExternalEncoding", 1, codespaces + "\n" + """
            3 begincidchar
            <41> 3
            <900104> 4
            <E000002A> 2
            endcidchar
            1 begincidrange
            <8141> <8142> 1
            endcidrange
            """);
        string unicode = CMap("ExternalText", 2, codespaces + "\n" + """
            2 beginbfchar
            <41> <0043>
            <900104> <0044>
            endbfchar
            2 beginbfrange
            <8141> <8142> <0041>
            <E000002A> <E000002A> [<0042>]
            endbfrange
            """);
        byte[] bytes = CompositeFixture(textProgram: "BT /F1 12 Tf 15 170 Td [<418141> 80 <900104E000002A>] TJ ET",
            cmaps: (encoding, unicode));
        byte[] identity = CompositeFixture(textProgram: "BT /F1 12 Tf 15 170 Td [<00030001> 80 <00040002>] TJ ET");
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var copied, default));
        Assert.Equal("CADB", copied);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 1, out var pages, default));
        Assert.True(NativePdfStructure.TryReadSearchPages(identity, 1, out var expectedPages, default));
        Assert.Equal(Assert.Single(expectedPages).Glyphs, Assert.Single(pages).Glyphs);
        var result = await DocumentOutput.SearchPdfTextAsync([.. bytes], "ADB");
        var match = Assert.Single(Assert.Single(result.Hits).Occurrences);
        Assert.NotEmpty(match.Bounds);

        foreach (string invalid in new[] { "419001", "418200" })
        {
            byte[] broken = CompositeFixture(textProgram: $"BT /F1 12 Tf 15 170 Td <{invalid}> Tj ET", cmaps: (encoding, unicode));
            Assert.False(NativePdfStructure.TryReadPageText(broken, 1, out _, default));
            Assert.False(NativePdfStructure.TryReadSearchPages(broken, 1, out _, default));
        }
    }

    internal static string CMap(string name, int type, string sections, string? inherited = null) => $"""
        /CIDInit /ProcSet findresource begin
        12 dict begin
        begincmap
        {(inherited is null ? "" : $"/{inherited} usecmap")}
        /CIDSystemInfo 3 dict dup begin
        /Registry (Adobe) def
        /Ordering ({(type == 1 ? "Identity" : "UCS")}) def
        /Supplement 0 def
        end def
        /CMapName /{name} def
        /CMapType {type} def
        /WMode 0 def
        {sections}
        endcmap
        CMapName currentdict /CMap defineresource pop
        end
        end
        """;

    internal static byte[] CompositeFixture(Func<byte[], byte[]>? encodeText = null, string? textProgram = null,
        string? namedProperties = null, (string Encoding, string Unicode)? cmaps = null)
    {
        using var result = new MemoryStream();
        var writer = new NativePdfObjects(result, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve();
        int content = writer.Reserve(), font = writer.Reserve(), descendant = writer.Reserve();
        int widths = writer.Reserve(), cidMap = writer.Reserve(), unicode = writer.Reserve();
        int embedded = writer.Reserve(), info = writer.Reserve();
        int properties = namedProperties is null ? 0 : writer.Reserve();
        int cmap = cmaps is null ? 0 : writer.Reserve();
        byte[] sfnt = new FixtureFontResolver().GetFont("fixture-font");
        Assert.True(ManagedOpenTypeFace.TryOpen(sfnt, 0, out var face));
        byte[] glyphIds = new byte[10];
        for (int index = 0; index < 4; index++)
            BinaryPrimitives.WriteUInt16BigEndian(glyphIds.AsSpan(2 * (index + 1)), face!.FindGlyph('A' + index));
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        string markedResources = properties == 0 ? "" : $"/Properties << /Alternate {properties} 0 R >>";
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 200 200] " +
            $"/Resources << /Font << /F1 {font} 0 R >> {markedResources} >> /Contents {content} 0 R >>");
        if (namedProperties is not null) writer.Object(properties, namedProperties);
        string encoding = cmap == 0 ? "/Identity-H" : $"{cmap} 0 R";
        writer.Object(font, $"<< /Type /Font /Subtype /Type0 /BaseFont /Fixture /Encoding {encoding} " +
            $"/DescendantFonts [{descendant} 0 R] /ToUnicode {unicode} 0 R >>");
        writer.Object(descendant, "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Fixture " +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
            $"/DW 900 /W {widths} 0 R /CIDToGIDMap {cidMap} 0 R " +
            $"/FontDescriptor << /Type /FontDescriptor /FontName /Fixture /Flags 32 /FontBBox [0 -250 1100 850] " +
            $"/ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 750 /StemV 70 /FontFile2 {embedded} 0 R >> >>");
        writer.Object(widths, "[1 [600] 2 3 750]");
        writer.Stream(cidMap, "", glyphIds);
        writer.Stream(embedded, $"/Length1 {sfnt.Length}", sfnt);
        byte[] program = Encoding.ASCII.GetBytes(textProgram ?? "BT /F1 12 Tf 15 170 Td [<00010002> 80 <00030004>] TJ ET");
        if (encodeText is null)
            writer.RawObject(content, Encoding.ASCII.GetBytes($"<< /Length {program.Length} >>"), program, stream: true);
        else
        {
            byte[] encoded = encodeText(program);
            writer.RawObject(content, Encoding.ASCII.GetBytes($"<< /Length {encoded.Length} /Filter /FlateDecode >>"), encoded, stream: true);
        }
        if (cmaps is { } maps)
        {
            writer.Stream(cmap, "/Type /CMap /CMapName /ExternalEncoding /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >>",
                Encoding.ASCII.GetBytes(maps.Encoding));
            writer.Stream(unicode, "", Encoding.ASCII.GetBytes(maps.Unicode));
        }
        else writer.Stream(unicode, "", """
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def
            /CMapName /ExternalComposite def
            /CMapType 2 def
            1 begincodespacerange
            <0000> <ffff>
            endcodespacerange
            2 beginbfrange
            <0001> <0003> <0041>
            <0004> <0004> [<0044>]
            endbfrange
            endcmap
            CMapName currentdict /CMap defineresource pop
            end
            end
            """u8);
        writer.Object(info, "<< /Title (Composite text) >>");
        writer.Finish(catalog, info);
        return result.ToArray();
    }

    private static byte[] Compress(byte[] program)
    {
        using var result = new MemoryStream();
        using (var stream = new ZLibStream(result, CompressionLevel.Optimal, leaveOpen: true))
            stream.Write(program);
        return result.ToArray();
    }

    internal sealed class FixtureFontResolver : IFontResolver
    {
        public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) => new("fixture-font");

        public byte[] GetFont(string faceName)
        {
            string[] locations = OperatingSystem.IsWindows()
                ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")]
                : ["/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf"];
            return File.ReadAllBytes(locations.First(File.Exists));
        }
    }
}
