using System.Text;
using Jalium.Works.Output;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

[Collection("PDFsharp font fixtures")]
public sealed class NativePdfFormTextTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedImportedPageFormsPreserveTextOrderAndSearchGeometry(bool compressed)
    {
        var bytes = ImportedPageFixture(compressed);
        using var original = PdfFile.Open(bytes);
        string expected = ContentOrderTextExtractor.GetText(original.GetPage(1));
        Assert.Equal(2, expected.Split("Café costs €12.50", StringSplitOptions.None).Length - 1);
        Assert.Equal(2, expected.Split("North  team (draft).", StringSplitOptions.None).Length - 1);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal(expected, text);
        Assert.Equal(expected, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        NativePdfExternalTextTests.AssertGlyphs(original.GetPage(1), Assert.Single(pages));

        var result = await DocumentOutput.SearchPdfTextAsync([.. bytes], "North team");
        var legacy = await LegacyPdfOracle.SearchAsync([.. bytes], "North team", default);
        var occurrences = Assert.Single(result.Hits).Occurrences;
        var expectedOccurrences = Assert.Single(legacy.Hits).Occurrences;
        Assert.Equal(2, occurrences.Length);
        for (int i = 0; i < occurrences.Length; i++)
        {
            Assert.Equal(expectedOccurrences[i].Preview, occurrences[i].Preview);
            var box = Assert.Single(occurrences[i].Bounds);
            var expectedBox = Assert.Single(expectedOccurrences[i].Bounds);
            Assert.Equal(expectedBox.X, box.X, 6);
            Assert.Equal(expectedBox.Y, box.Y, 6);
            Assert.Equal(expectedBox.Width, box.Width, 6);
            Assert.Equal(expectedBox.Height, box.Height, 6);
        }
    }

    [Fact]
    public void NestedFormsComposeMatricesAndKeepTheirResourcesAndClipsLocal()
    {
        byte[] bytes = NestedFixture();
        using var original = PdfFile.Open(bytes);
        var page = original.GetPage(1);
        string expected = ContentOrderTextExtractor.GetText(page);
        Assert.Equal(string.Join(Environment.NewLine, "Page", "Outer", "Inner", "Local", "Legacy", "Back"), expected);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var actual, default));
        Assert.Equal(expected, actual);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        var geometry = Assert.Single(pages);
        NativePdfExternalTextTests.AssertGlyphs(page, geometry);

        var glyphs = geometry.Glyphs.ToArray();
        Assert.Equal(new NativePdfTextPoint(74, 121), glyphs[9].Start);
        Assert.Equal(6.3, glyphs[9].End.X - glyphs[9].Start.X, 6);
        Assert.Equal(6, glyphs[14].End.X - glyphs[14].Start.X, 6);
        Assert.Equal(5, glyphs[^4].End.X - glyphs[^4].Start.X, 6);
    }

    [Theory]
    [InlineData("0 0 14 60", "")]
    [InlineData("0 0 70 60", "0 0 14 60 re W n")]
    public void CutInkInFormBoundsOrLocalPathRequiresSearchFallback(string bounds, string clip)
    {
        byte[] bytes = NestedFixture(bounds, clip);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Contains("Inner", text);
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        Assert.True(pages.IsDefault);
    }

    [Theory]
    [InlineData("/Self Do", "")]
    [InlineData("Q", "")]
    [InlineData("q", "")]
    [InlineData("", "/OC 4 0 R")]
    [InlineData("", "/Ref << /Page 1 >>")]
    [InlineData("", "/Group << /S /Transparency >>")]
    public void UnsupportedOrUnbalancedFormsDeclineTheWholePage(string instruction, string options)
    {
        byte[] bytes = NestedFixture(innerPrefix: instruction, innerOptions: options);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Null(text);
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        Assert.True(pages.IsDefault);
    }

    [Fact]
    public void RepeatedFormReferencesStayWithinExpansionBudget()
    {
        string repeated = string.Concat(Enumerable.Repeat("/Legacy Do\n", 1_025));
        byte[] bytes = NestedFixture(pageProgram: repeated);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out _, default));
    }

    [Fact]
    public void TaggedIsolatedFormAndPageArtifactScopesKeepTheirOwnBoundaries()
    {
        const string page = "/Artifact BMC q 1 0 0 1 30 70 cm /Outer Do Q EMC";
        byte[] bytes = NestedFixture(innerPrefix: "/P << /MCID 0 >> BDC", innerSuffix: "EMC",
            innerOptions: "/Group << /Type /Group /S /Transparency /I true >> /StructParents 0", pageProgram: page);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var actual, default));
        using var original = PdfFile.Open(bytes);
        Assert.Equal(ContentOrderTextExtractor.GetText(original.GetPage(1)), actual);
        Assert.Contains("Inner", actual);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        NativePdfExternalTextTests.AssertGlyphs(original.GetPage(1), Assert.Single(pages));

        byte[] crossing = NestedFixture(innerPrefix: "EMC", pageProgram: page);
        Assert.False(NativePdfStructure.TryReadPageText(crossing, 1, out _, default));
        Assert.False(NativePdfStructure.TryReadSearchPages(crossing, 500, out _, default));
    }

    internal static byte[] ImportedPageFixture(bool compressed)
    {
        using var input = new MemoryStream(NativePdfExternalTextTests.CreatePdfSharpFile(compressed));
        using var template = XPdfForm.FromStream(input);
        using var document = new PdfDocument();
        document.Options.CompressContentStreams = compressed;
        document.Options.NoCompression = !compressed;
        var page = document.AddPage();
        using (var canvas = XGraphics.FromPdfPage(page))
        {
            canvas.DrawImage(template, 35, 40, 300, 350);
            canvas.DrawImage(template, 20, 440, 340, 330);
        }
        using var result = new MemoryStream();
        document.Save(result, closeStream: false);
        return result.ToArray();
    }

    private static byte[] NestedFixture(string innerBounds = "0 0 70 60", string innerPrefix = "",
        string innerOptions = "", string? pageProgram = null, string innerSuffix = "")
    {
        using var result = new MemoryStream();
        var writer = new NativePdfObjects(result, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve(), content = writer.Reserve();
        int outer = writer.Reserve(), inner = writer.Reserve(), legacy = writer.Reserve();
        int pageFont = writer.Reserve(), outerFont = writer.Reserve(), innerFont = writer.Reserve();
        int descriptor = writer.Reserve(), embedded = writer.Reserve();
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] " +
            $"/Resources << /Font << /Shared {pageFont} 0 R >> /XObject << /Outer {outer} 0 R /Legacy {legacy} 0 R >> >> >>");
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 240 240] /Contents {content} 0 R >>");
        writer.Stream(content, "", Encoding.ASCII.GetBytes(pageProgram ?? """
            BT /Shared 10 Tf 18 210 Td (Page) Tj ET
            q 1 0 0 1 30 70 cm /Outer Do Q
            /Legacy Do
            BT /Shared 10 Tf 25 15 Td (Back) Tj ET
            """));
        writer.Stream(outer, $"/Type /XObject /Subtype /Form /FormType 1 /BBox [0 0 140 100] /Matrix [1 0 0 1 12 8] " +
            $"/Resources << /Font << /Shared {outerFont} 0 R >> /XObject << /Inner {inner} 0 R >> >>", """
            BT /Shared 10 Tf 8 80 Td (Outer) Tj ET
            /Inner Do
            BT /Shared 10 Tf 5 10 Td (Local) Tj ET
            """u8);
        writer.Stream(inner, $"/Type /XObject /Subtype /Form /BBox [{innerBounds}] /Matrix [1.2 0 0 1.2 20 25] " +
            $"/Resources << /Font << /Shared {innerFont} 0 R >> /XObject << /Self {inner} 0 R >> >> {innerOptions}",
            Encoding.ASCII.GetBytes(innerPrefix + "\n75 Tz BT /Shared 10 Tf 10 15 Td (Inner) Tj ET\n" + innerSuffix));
        writer.Stream(legacy, "/Type /XObject /Subtype /Form /BBox [0 0 140 80]", "BT /Shared 10 Tf 20 55 Td (Legacy) Tj ET"u8);
        WriteFont(pageFont, 500);
        WriteFont(outerFont, 600);
        WriteFont(innerFont, 700);
        writer.Object(descriptor, "<< /Type /FontDescriptor /FontName /Fixture /Flags 32 /FontBBox [0 -250 1100 850] " +
            $"/ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 750 /StemV 70 /FontFile2 {embedded} 0 R >>");
        byte[] font = new NativePdfExternalTextTests.FixtureFontResolver().GetFont("fixture-font");
        writer.Stream(embedded, $"/Length1 {font.Length}", font);
        writer.Finish(catalog, 0);
        return result.ToArray();

        void WriteFont(int id, int width) => writer.Object(id,
            $"<< /Type /Font /Subtype /TrueType /BaseFont /Fixture /Encoding /WinAnsiEncoding /FirstChar 32 /LastChar 126 " +
            $"/Widths [{string.Join(' ', Enumerable.Repeat(width, 95))}] /FontDescriptor {descriptor} 0 R >>");
    }
}
