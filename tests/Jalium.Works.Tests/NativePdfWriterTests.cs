using System.Numerics;
using System.Text;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace Jalium.Works.Tests;

public sealed class NativePdfWriterTests
{
    [Fact]
    public void WritesVectorPathsAndReopensNamedDestinationsAndImages()
    {
        var document = new NativePdfWriter("矢量测试", "A deterministic revision");
        var first = document.AddPage(320, 240);
        var path = new NativePdfPath().MoveTo(12, 15).LineTo(82, 15).CurveTo(90, 20, 75, 95, 8, 72).Close();
        first.Save();
        first.Transform(Matrix3x2.CreateTranslation(7, 17));
        first.Clip(path, evenOdd: true);
        first.Fill(path, new(0, 100, 160, 192));
        first.Stroke(path, new(255, 0, 0), 1.5, 1, 2, 5);
        first.Restore();
        first.DrawImage(new(1, 2, [192, 40, 35, 255, 38, 173, 69, 128]), new(60, 125, 40, 70));
        first.AddNamedLink(new(24, 105, 75, 20), "第2页");
        first.AddWebLink(new(24, 140, 85, 20), new Uri("https://example.com/path?example=true"));
        document.AddPage(480, 300);
        document.AddDestination("第2页", 2, 12, 48);

        using var output = new MemoryStream();
        document.Write(output);
        output.Position = 0;
        using var imported = PdfReader.Open(output, PdfDocumentOpenMode.Import);
        Assert.Equal("矢量测试", imported.Info.Title);
        Assert.Equal("A deterministic revision", imported.Info.Subject);
        Assert.Equal(2, imported.PageCount);
        Assert.Equal(480d, imported.Pages[1].Width.Point);
        var page = imported.Pages[0];
        var names = imported.Internals.Catalog.Elements.GetDictionary("/Names")!.Elements
            .GetDictionary("/Dests")!.Elements.GetArray("/Names")!;
        Assert.Equal("第2页", Assert.IsType<PdfString>(names.Elements[0]).Value);
        var target = Assert.IsType<PdfArray>(names.Elements[1]);
        Assert.Equal(imported.Pages[1].Reference!.ObjectID, Assert.IsType<PdfReference>(target.Elements[0]).ObjectID);
        var links = page.Elements.GetArray("/Annots")!;
        var named = Assert.IsAssignableFrom<PdfDictionary>(Assert.IsType<PdfReference>(links.Elements[0]).Value);
        var web = Assert.IsAssignableFrom<PdfDictionary>(Assert.IsType<PdfReference>(links.Elements[1]).Value);
        Assert.Equal("第2页", named.Elements.GetString("/Dest"));
        Assert.Equal("https://example.com/path?example=true", web.Elements.GetDictionary("/A")!.Elements.GetString("/URI"));

        var content = Encoding.ASCII.GetString(page.Contents.CreateSingleContent().Stream!.UnfilteredValue);
        Assert.Contains("W* n", content);
        Assert.Contains(" c\n", content);
        Assert.Contains("1 J\n2 j\n5 M", content);
        var image = page.Elements.GetDictionary("/Resources")!.Elements.GetDictionary("/XObject")!.Elements.GetDictionary("/I1")!;
        Assert.True(image.Elements.GetBoolean("/Interpolate"));
        var mask = image.Elements.GetDictionary("/SMask")!;
        Assert.True(mask.Elements.GetBoolean("/Interpolate"));
        Assert.Equal(new byte[] { 255, 128 }, mask.Stream!.UnfilteredValue);
    }

    [Fact]
    public void WritesSearchablePositionedGlyphsAndTheCompleteSelectedFont()
    {
        var face = LoadFace();
        var chosen = new NativePdfFont(face);
        Assert.NotEqual((ushort)0, face.FindGlyph(0xfb01));
        var document = new NativePdfWriter("Positioned glyphs");
        var page = document.AddPage(320, 240);
        page.DrawGlyphRun(chosen, 15, [new(face.FindGlyph('H'), 23.25, 120.5, "H"),
            new(face.FindGlyph('i'), 35, 120.5, "i")], new(0, 0, 0));
        page.DrawGlyphRun(chosen, 15, [new(face.FindGlyph(0xfb01), 40, 155, "fi")], new(0, 0, 0), "fi");

        using var output = new MemoryStream();
        document.Write(output);
        using var extracted = UglyToad.PdfPig.PdfDocument.Open(output.ToArray(), new() { UseActualText = true });
        var reopened = extracted.GetPage(1);
        var text = ContentOrderTextExtractor.GetText(reopened);
        Assert.Contains("Hi", text);
        Assert.Contains("fi", text);
        Assert.Equal(23.25, reopened.Letters[0].StartBaseLine.X, 3);
        Assert.Equal(119.5, reopened.Letters[0].StartBaseLine.Y, 3);
        output.Position = 0;
        using var imported = PdfReader.Open(output, PdfDocumentOpenMode.Import);
        var parentFont = imported.Pages[0].Elements.GetDictionary("/Resources")!.Elements.GetDictionary("/Font")!
            .Elements.GetDictionary("/F1")!;
        var reference = Assert.IsType<PdfReference>(parentFont.Elements.GetArray("/DescendantFonts")!.Elements[0]);
        var descendant = Assert.IsAssignableFrom<PdfDictionary>(reference.Value);
        var descriptor = descendant.Elements.GetDictionary("/FontDescriptor")!;
        Assert.Equal(face.CreateStandaloneFont(), descriptor.Elements.GetDictionary("/FontFile2")!.Stream!.UnfilteredValue);
    }

    [Fact]
    public async Task SubsetsOverBudgetFontWithoutChangingGlyphsOrPublishingAPartialFile()
    {
        var face = LoadFace();
        var font = new NativePdfFont(face);
        ushort glyph = face.FindGlyph('é');
        var writer = new NativePdfWriter("Subset");
        writer.AddPage(300, 200).DrawGlyphRun(font, 18, [new(glyph, 20, 60, "é")], new(0, 0, 0));
        using var output = new MemoryStream();
        Assert.False(writer.TryWrite(output, 100, default));
        Assert.Equal(0, output.Length);

        int budget = font.FullProgramSize - 1;
        Assert.True(writer.TryWrite(output, budget, default));
        byte[] bytes = output.ToArray();
        Assert.Equal("é", await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        using var oracle = UglyToad.PdfPig.PdfDocument.Open(bytes);
        Assert.Equal("é", Assert.Single(oracle.GetPage(1).Letters).Value);

        output.Position = 0;
        using var imported = PdfReader.Open(output, PdfDocumentOpenMode.Import);
        var parent = imported.Pages[0].Elements.GetDictionary("/Resources")!.Elements.GetDictionary("/Font")!
            .Elements.GetDictionary("/F1")!;
        var descendant = Assert.IsAssignableFrom<PdfDictionary>(Assert.IsType<PdfReference>(
            parent.Elements.GetArray("/DescendantFonts")!.Elements[0]).Value);
        var descriptor = descendant.Elements.GetDictionary("/FontDescriptor")!;
        string name = descriptor.Elements.GetName("/FontName");
        Assert.Matches("^/[A-Z]{6}\\+", name);
        Assert.Equal(name, descendant.Elements.GetName("/BaseFont"));
        Assert.Equal(name, parent.Elements.GetName("/BaseFont"));
        byte[] program = descriptor.Elements.GetDictionary("/FontFile2")!.Stream!.UnfilteredValue;
        Assert.InRange(program.Length, 1, budget);
        Assert.True(ManagedOpenTypeFace.TryOpen(program, 0, out var subset));
        Assert.Equal(face.GetGlyphBounds(glyph), subset!.GetGlyphBounds(glyph));
        Assert.Equal(face.GetAdvance(glyph), subset.GetAdvance(glyph));
        using var again = new MemoryStream();
        Assert.True(writer.TryWrite(again, budget, default));
        Assert.Equal(bytes, again.ToArray());
    }

    private static ManagedOpenTypeFace LoadFace()
    {
        string[] paths = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")]
            : ["/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf"];
        byte[] source = File.ReadAllBytes(paths.First(File.Exists));
        Assert.True(ManagedOpenTypeFace.TryOpen(source, 0, out var face));
        return face!;
    }

    [Fact]
    public void RejectsUnresolvedLinksAndUnbalancedGraphicsBeforeWriting()
    {
        var brokenLink = new NativePdfWriter("Broken link");
        brokenLink.AddPage(320, 240).AddNamedLink(new(2, 3, 8, 7), "missing target");
        using var output = new MemoryStream();
        Assert.Throws<InvalidOperationException>(() => brokenLink.Write(output));
        Assert.Equal(0, output.Length);

        var brokenState = new NativePdfWriter("Unbalanced state");
        brokenState.AddPage(320, 240).Save();
        Assert.Throws<InvalidOperationException>(() => brokenState.Write(output));
        Assert.Equal(0, output.Length);
    }
}
