using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using SkiaSharp;
using EngineDeck = Jalium.Works.Engine.PresentationDocument;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideTextTests
{
    [Fact]
    public async Task PptxTextInsetsFitAndUniformSpacingSurviveAnEditableCopy()
    {
        var box = new SlideTextBox(12, 8, 9, 5, SlideTextAnchor.Center, Wrap: false, Fit: SlideTextFit.ShrinkText,
            FontScale: .85, LineSpaceReduction: .1, LineSpacingPoints: 26.5, LatinFont: "Arial", EastAsianFont: "SimSun");
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(20, 40, 200, 110), "标题\nSummary") { TextBox = box };
        var deck = new EngineDeck(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [item])]);
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var first = Path.Combine(temp.FullName, "first.pptx");
            await DocumentStore.SaveAsync(DocumentSession.FromDocument(deck), first);
            using (var package = Pptx.Open(first, false))
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package));

            var imported = await DocumentStore.OpenAsync(first);
            Assert.Equal(item, Assert.IsType<EngineDeck>(imported.Snapshot.Document).Slides[0].Objects[0]);
            Assert.Empty(imported.Notices);

            var native = Path.Combine(temp.FullName, "editable.jwork");
            await DocumentStore.SaveAsync(imported, native);
            var copy = await DocumentStore.OpenAsync(native);
            Assert.Equal(item, Assert.IsType<EngineDeck>(copy.Snapshot.Document).Slides[0].Objects[0]);

            var second = Path.Combine(temp.FullName, "second.pptx");
            await DocumentStore.SaveAsync(copy, second);
            var exported = await DocumentStore.OpenAsync(second);
            Assert.Equal(item, Assert.IsType<EngineDeck>(exported.Snapshot.Document).Slides[0].Objects[0]);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, "Launch readiness approved")]
    [InlineData(true, "Launch review\nReadiness verified\nApproved to proceed")]
    public async Task UniformPptxTextShrinksToFitTheSameFrameAsRichText(bool wrap, string text)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(20, 20, 98, 32),
            text, PointSize: 24, Color: "#000000")
        {
            TextBox = new(3, 3, 3, 3, Wrap: wrap, Fit: SlideTextFit.ShrinkText)
        };
        var input = new EngineDeck(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [shape])], 140, 80);
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "autofit.pptx");
            await DocumentStore.SaveAsync(DocumentSession.FromDocument(input), path);
            var imported = await DocumentStore.OpenAsync(path);
            var deck = Assert.IsType<EngineDeck>(imported.Snapshot.Document);
            var plain = Assert.Single(deck.Slides[0].Objects);
            Assert.Null(plain.RichText);
            Assert.Equal(SlideTextFit.ShrinkText, plain.TextBox?.Fit);
            Assert.Equal(1d, plain.TextBox?.FontScale);
            var withRichText = plain.WithRichText(SlideRichText.FromPlainText(plain.Text)) with { Id = Guid.NewGuid() };
            var snapshot = DocumentSession.FromDocument(deck with
            {
                Slides = [deck.Slides[0], new Slide(Guid.NewGuid(), "#FFFFFF", [withRichText])]
            }).Snapshot;

            using var plainImage = await Render(1);
            using var richImage = await Render(2);
            Assert.Equal(richImage.Pixels, plainImage.Pixels);

            var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Slide autofit");
            var lastWord = wrap ? "proceed" : "approved";
            Assert.Equal(2, (await DocumentOutput.FindPdfAsync([.. pdf.Bytes], lastWord)).Length);

            async Task<SKBitmap> Render(int page)
            {
                using var output = new MemoryStream();
                await DocumentOutput.RenderPagePngAsync(snapshot, output, new PngPageOptions(PageNumber: page, Dpi: 72));
                return SKBitmap.Decode(output.ToArray());
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SingleShapeRendersLineSpacingAndBottomAnchorInFixedLayout()
    {
        var box = new SlideTextBox(11, 7, 5, 9, Wrap: false, LineSpacingPoints: 29);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(18, 20, 90, 115),
            "AAAA BBBB CCCC\nAAAA BBBB CCCC", PointSize: 16, Color: "#000000") { TextBox = box };
        var top = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        var bottom = new Slide(Guid.NewGuid(), "#FFFFFF", [shape with
        {
            Id = Guid.NewGuid(),
            TextBox = box with { Anchor = SlideTextAnchor.Bottom }
        }]);
        var wrap = new Slide(Guid.NewGuid(), "#FFFFFF", [shape with
        {
            Id = Guid.NewGuid(),
            TextBox = box with { Wrap = true }
        }]);
        var snapshot = DocumentSession.FromDocument(new EngineDeck(Guid.NewGuid(), [top, bottom, wrap], 160, 170)).Snapshot;
        var (left, topLines) = await GetInk(1);
        var (_, bottomLines) = await GetInk(2);
        var (_, wrappedLines) = await GetInk(3);
        Assert.InRange(left, 29, 32);
        Assert.Equal(2, topLines.Count);
        Assert.Equal(2, bottomLines.Count);
        Assert.True(wrappedLines.Count > topLines.Count);
        Assert.Equal(29, topLines[1] - topLines[0]);
        Assert.Equal(29, bottomLines[1] - bottomLines[0]);
        Assert.True(bottomLines[0] - topLines[0] > 35);

        async Task<(int Left, List<int> Lines)> GetInk(int page)
        {
            using var output = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, output, new PngPageOptions(PageNumber: page, Dpi: 72));
            using var pixels = SKBitmap.Decode(output.ToArray());
            int left = pixels.Width;
            var lines = new List<int>();
            bool previous = false;
            for (int y = 0; y < pixels.Height; y++)
            {
                bool ink = false;
                for (int x = 0; x < pixels.Width; x++)
                {
                    if (pixels.GetPixel(x, y).Red >= 127)
                        continue;
                    left = Math.Min(left, x);
                    ink = true;
                }
                if (ink && !previous)
                    lines.Add(y);
                previous = ink;
            }
            return (left, lines);
        }
    }
}
