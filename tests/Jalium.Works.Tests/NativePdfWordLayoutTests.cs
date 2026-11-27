using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfWordLayoutTests
{
    [Fact]
    public async Task DefaultWordLayoutKeepsWordOrderRectanglesAndIdentitiesAcrossPages()
    {
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var body = new TextFormat(family, 12);
        var heading = new TextFormat(family, 18, Bold: true);
        var paragraphs = new List<TextParagraph>
        {
            new(Guid.NewGuid(), [new("Quarterly report", heading)], Alignment: ParagraphAlignment.Center),
            new(Guid.NewGuid(), [new("  Forecasts,  due Friday,  include Café and GP-4. “Approved!”", body)]),
            new(Guid.NewGuid(), [new("A long line of running prose separates separate words and follows the reporting period as new figures arrive.", body)],
                Alignment: ParagraphAlignment.Justify)
        };
        paragraphs.AddRange(Enumerable.Range(0, 12).Select(index =>
            new TextParagraph(Guid.NewGuid(), [new($"Section {index + 1} — budgets, coverage, and next steps.", body)])));
        var document = new TextDocument(Guid.NewGuid(), [.. paragraphs], new(390, 240, 26, 28, 26, 28));
        var snapshot = new DocumentSnapshot(19, document);
        var layout = await WorksLayout.BuildAsync(snapshot, new(), null, default);
        Assert.True(layout.Pages.Length > 1);
        var rendered = await DocumentOutput.RenderPdfAsync(snapshot, "Word layout test");
        Assert.True(NativePdfStructure.TryReadLayoutPages(rendered.Bytes, 200, out _, default), rendered.RendererVersion);
        Assert.True(NativeWordLayoutWords.TryRead(rendered, 200, out var native, default));
        Assert.Equal(layout.Pages.Length, native.Length);
        Assert.Contains(layout.Pages.SelectMany(page => page.Content), word => word.Label == "Café");
        Assert.Contains(layout.Pages.SelectMany(page => page.Content), word => word.Label == "“Approved!”");

        using var oracle = PdfFile.Open(layout.FixedPagePdf.ToArray(), new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
        foreach (var page in layout.Pages)
        {
            var reference = oracle.GetPage(page.PageNumber);
            Assert.Equal(new LayoutRect(0, 0, reference.Width, reference.Height), page.Bounds);
            var expected = reference.GetWords().Select(word =>
            {
                var bounds = word.BoundingBox;
                return (word.Text, Rectangle: new LayoutRect(bounds.Left, reference.Height - bounds.Top,
                    bounds.Right - bounds.Left, bounds.Top - bounds.Bottom));
            }).Where(word => word.Rectangle.IsValid && word.Rectangle.Width > 0 && word.Rectangle.Height > 0).ToArray();
            Assert.Equal(expected.Select(word => word.Text), page.Content.Select(node => node.Label));
            for (int i = 0; i < expected.Length; i++)
            {
                var actual = page.Content[i];
                var bounds = expected[i].Rectangle;
                Assert.Equal(LayoutRole.Text, actual.Role);
                Assert.Equal(0, actual.Layer);
                Assert.Null(actual.ObjectId);
                Assert.Equal(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(
                    FormattableString.Invariant($"{document.Id:N}/{snapshot.Revision}/{page.PageNumber}/{i}"))).AsSpan(0, 16)), actual.Id);
                Assert.InRange(actual.Bounds.X - bounds.X, -0.000001, 0.000001);
                Assert.InRange(actual.Bounds.Y - bounds.Y, -0.000001, 0.000001);
                Assert.InRange(actual.Bounds.Width - bounds.Width, -0.000001, 0.000001);
                Assert.InRange(actual.Bounds.Height - bounds.Height, -0.000001, 0.000001);
            }
        }
    }

    [Fact]
    public async Task UnsupportedLaterWordPageKeepsTheWholeDocumentOnExistingLayout()
    {
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var normal = new TextFormat(family, 12);
        var large = normal with { PointSize = 20 };
        var first = new TextParagraph(Guid.NewGuid(), [new("First page retains its word positions.", normal)]);
        var second = new TextParagraph(Guid.NewGuid(), [new("Normal", normal), new("Larger", large), new(" continuation.", normal)]);
        var document = new TextDocument(Guid.NewGuid(), [first, second], new()) { SectionBreaks = [new(first.Id)] };
        var snapshot = new DocumentSnapshot(14, document);
        var layout = await WorksLayout.BuildAsync(snapshot, new(), null, default);
        var rendered = await DocumentOutput.RenderPdfAsync(snapshot, "Mixed word layout test");
        Assert.Contains(rendered.RendererVersion, new[] { DocumentOutput.NativeWordPdfVersion, DocumentOutput.NativeWordManagedPdfVersion });
        Assert.Equal(2, rendered.PageCount);
        Assert.False(NativeWordLayoutWords.TryRead(rendered, 200, out var declined, default));
        Assert.True(declined.IsDefault);
        using var oracle = PdfFile.Open(layout.FixedPagePdf.ToArray(), new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
        Assert.Equal(2, layout.Pages.Length);
        for (int i = 0; i < layout.Pages.Length; i++)
            Assert.Equal(oracle.GetPage(i + 1).GetWords().Select(word => word.Text),
                layout.Pages[i].Content.Select(word => word.Label));
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(80, false)]
    public void NativeWordLayoutKeepsFullInkBoundsForPartiallyClippedVisibleGlyphs(double clipLeft, bool isVisible)
    {
        var face = OpenFace(bold: false);
        var writer = new NativePdfWriter("Word layout clip");
        var page = writer.AddPage(200, 150);
        page.Clip(new NativePdfPath().MoveTo(clipLeft, 10).LineTo(180, 10).LineTo(180, 130).LineTo(clipLeft, 130).Close());
        page.DrawGlyphRun(new NativePdfFont(face), 16, [new(face.FindGlyph('A'), 30, 45, "A")], new(0, 0, 0));
        using var output = new MemoryStream();
        writer.Write(output);
        var rendered = new PdfArtifact(14, 1, output.ToArray()) { RendererVersion = DocumentOutput.NativeWordManagedPdfVersion };
        Assert.False(NativePdfStructure.TryReadSearchPages(rendered.Bytes, 200, out _, default));
        Assert.Equal(isVisible, NativeWordLayoutWords.TryRead(rendered, 200, out var layout, default));
        if (!isVisible)
        {
            Assert.True(layout.IsDefault);
            return;
        }

        var native = Assert.Single(Assert.Single(layout).Words!);
        using var oracle = PdfFile.Open(rendered.Bytes, new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
        var bounds = Assert.Single(oracle.GetPage(1).GetWords()).BoundingBox;
        Assert.Equal("A", native.Text);
        Assert.True(native.Bounds.X < clipLeft);
        Assert.Equal(bounds.Left, native.Bounds.X, 6);
        Assert.Equal(150 - bounds.Top, native.Bounds.Y, 6);
        Assert.Equal(bounds.Width, native.Bounds.Width, 6);
        Assert.Equal(bounds.Height, native.Bounds.Height, 6);
    }

    [Theory]
    [InlineData(.06, true)]
    [InlineData(.12, false)]
    public void NativeWordLayoutChecksSpacingAtSameSizeFontChanges(double gapFactor, bool shouldUseNativeLayout)
    {
        const double points = 16;
        var regular = OpenFace(bold: false);
        var bold = OpenFace(bold: true);
        ushort a = regular.FindGlyph('A'), b = bold.FindGlyph('b');
        double next = 30 + points * (regular.GetAdvance(a) / (double)regular.UnitsPerEm +
            gapFactor * bold.GetAdvance(b) / bold.UnitsPerEm);
        var writer = new NativePdfWriter("Word layout font change");
        var page = writer.AddPage(200, 150);
        page.DrawGlyphRun(new NativePdfFont(regular), points, [new(a, 30, 45, "A")], new(0, 0, 0));
        page.DrawGlyphRun(new NativePdfFont(bold), points, [new(b, next, 45, "b")], new(0, 0, 0));
        using var output = new MemoryStream();
        writer.Write(output);
        var rendered = new PdfArtifact(1, 1, output.ToArray()) { RendererVersion = DocumentOutput.NativeWordManagedPdfVersion };
        using var oracle = PdfFile.Open(rendered.Bytes, new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
        var prior = oracle.GetPage(1);
        Assert.NotEqual(prior.Letters[0].FontName, prior.Letters[1].FontName);
        Assert.Equal(shouldUseNativeLayout, NativeWordLayoutWords.TryRead(rendered, 200, out var layout, default));
        if (shouldUseNativeLayout)
        {
            var native = Assert.Single(Assert.Single(layout).Words!);
            var reference = Assert.Single(prior.GetWords());
            Assert.Equal("Ab", native.Text);
            Assert.Equal(reference.Text, native.Text);
            Assert.Equal(reference.BoundingBox.Width, native.Bounds.Width, 6);
            Assert.Equal(reference.BoundingBox.Height, native.Bounds.Height, 6);
        }
        else
        {
            Assert.True(layout.IsDefault);
            Assert.Equal(new[] { "A", "b" }, prior.GetWords().Select(word => word.Text));
        }
    }

    [Theory]
    [InlineData(DocumentOutput.ManagedWorksheetPdfVersion)]
    [InlineData(DocumentOutput.ManagedPresentationPdfVersion)]
    public void GeneratedOfficeWordLayoutSeparatesWideSameBaselineGaps(string renderer)
    {
        var regular = OpenFace(bold: false);
        var bold = OpenFace(bold: true);
        var writer = new NativePdfWriter("Separate labels");
        var page = writer.AddPage(250, 160);
        page.DrawGlyphRun(new NativePdfFont(regular), 12, [new(regular.FindGlyph('A'), 30, 48, "A")], new(0, 0, 0));
        page.DrawGlyphRun(new NativePdfFont(bold), 18, [new(bold.FindGlyph('B'), 130, 48, "B")], new(0, 0, 0));
        using var output = new MemoryStream();
        writer.Write(output);
        var artifact = new PdfArtifact(1, 1, output.ToArray()) { RendererVersion = renderer };
        Assert.True(NativeWordLayoutWords.TryRead(artifact, 200, out var layout, default));
        AssertMatchesPdfWords(artifact.Bytes, Assert.Single(layout).Words!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeneratedPresentationWordLayoutRequiresProvenClipOnlyWhileShowingText(bool textInside)
    {
        var face = OpenFace(bold: false);
        var font = new NativePdfFont(face);
        var writer = new NativePdfWriter("Artwork clip");
        var page = writer.AddPage(220, 160);
        page.Save();
        page.Clip(new NativePdfPath().MoveTo(20, 20).LineTo(160, 20).LineTo(80, 110).Close());
        page.FillRectangle(new(20, 20, 100, 60), new(75, 30, 70));
        if (textInside) page.DrawGlyphRun(font, 12, [new(face.FindGlyph('A'), 35, 52, "A")], new(0, 0, 0));
        page.Restore();
        page.DrawGlyphRun(font, 12, [new(face.FindGlyph('B'), 32, 140, "B")], new(0, 0, 0));
        using var output = new MemoryStream();
        writer.Write(output);
        var artifact = new PdfArtifact(1, 1, output.ToArray()) { RendererVersion = DocumentOutput.ManagedPresentationPdfVersion };
        Assert.Equal(!textInside, NativeWordLayoutWords.TryRead(artifact, 200, out var layout, default));
        if (!textInside) AssertMatchesPdfWords(artifact.Bytes, Assert.Single(layout).Words!);
    }

    private static void AssertMatchesPdfWords(byte[] bytes, IEnumerable<LayoutWord> words)
    {
        using var oracle = PdfFile.Open(bytes, new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
        var page = oracle.GetPage(1);
        var expected = page.GetWords().ToArray();
        var actual = words.ToArray();
        Assert.Equal(expected.Select(word => word.Text), actual.Select(word => word.Text));
        for (int i = 0; i < expected.Length; i++)
        {
            var bounds = expected[i].BoundingBox;
            Assert.Equal(bounds.Left, actual[i].Bounds.X, 6);
            Assert.Equal(page.Height - bounds.Top, actual[i].Bounds.Y, 6);
            Assert.Equal(bounds.Right - bounds.Left, actual[i].Bounds.Width, 6);
            Assert.Equal(bounds.Top - bounds.Bottom, actual[i].Bounds.Height, 6);
        }
    }

    private static ManagedOpenTypeFace OpenFace(bool bold)
    {
        string[] paths = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), bold ? "arialbd.ttf" : "arial.ttf")]
            : [Path.Combine("/usr/share/fonts/truetype/dejavu", bold ? "DejaVuSans-Bold.ttf" : "DejaVuSans.ttf"),
                Path.Combine("/usr/share/fonts/truetype/liberation2", bold ? "LiberationSans-Bold.ttf" : "LiberationSans-Regular.ttf")];
        Assert.True(ManagedOpenTypeFace.TryOpen(File.ReadAllBytes(paths.First(File.Exists)), 0, out var face));
        return face;
    }
}
