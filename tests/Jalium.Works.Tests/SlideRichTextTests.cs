using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideRichTextTests
{
    [Fact]
    public void CharacterFormattingExpandsPartialSelectionsToGraphemesAndPreservesOtherRuns()
    {
        const string combined = "a\u0301";
        const string emoji = "😺";
        var paragraph = SlideRichParagraph.FromPlainText("one " + combined + emoji + " two");
        var formatted = paragraph.Format(5, 2, style => style with { Underline = true, Color = "#285E94" });
        Assert.Equal(new[] { "one ", combined + emoji, " two" }, formatted.Runs.Select(run => run.Text));
        Assert.Null(formatted.Runs[0].Style);
        Assert.True(formatted.Runs[1].Style?.Underline);
        Assert.Null(formatted.Runs[2].Style);
        var edited = formatted.EditText("new " + combined + emoji + " two");
        Assert.Equal(formatted.Runs[1], edited.Runs[1]);
        Assert.Equal(formatted.Runs[2], edited.Runs[2]);
    }

    [Theory]
    [InlineData(Engine.DocumentFormat.Pptx)]
    [InlineData(Engine.DocumentFormat.Works)]
    public async Task NativeTextBodyPreservesParagraphsRunsAndBoxProperties(Engine.DocumentFormat format)
    {
        var original = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(32, 25, 520, 140), "Original");
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [original]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var rich = new SlideRichText([
            new([new("Review "), new("decision", new(PointSize: 26, Color: "#28649B", Bold: true, LatinFont: "Arial"))],
                ParagraphAlignment.Right, 20, 8, -14, 5.5, 7, LineSpacingPoints: 28,
                Bullet: SlideBulletKind.Character, BulletCharacter: "◆"),
            new([new("Approved\nCertified", new(Italic: true, Underline: true, EastAsianFont: "SimSun"))],
                ParagraphAlignment.Center, LeftIndent: 24, FirstLineIndent: -16, LineSpacingRatio: 1.25,
                Bullet: SlideBulletKind.ArabicPeriod, StartAt: 4),
            new([])
        ]);
        var layout = new SlideTextBox(11, 7, 8, 9, SlideTextAnchor.Center, Fit: SlideTextFit.ShrinkText, FontScale: .92,
            LineSpacingRatio: 1.15, LatinFont: "Arial", Columns: 2, ColumnGap: 15);
        Assert.Equal(1, PowerPointSdk.SetRichText(session, slide.Id, original.Id, rich, layout).Revision);
        Assert.True(session.Undo());
        Assert.Equal("Original", PowerPointSdk.GetRichText(session, slide.Id, original.Id).PlainText);
        Assert.True(session.Redo());

        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format == Engine.DocumentFormat.Pptx)
        {
            using (var native = Pptx.Open(stream, false))
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(issue => issue.Description));
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            using var part = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
            var document = XDocument.Load(part);
            XNamespace draw = "http://schemas.openxmlformats.org/drawingml/2006/main";
            Assert.Equal(3, document.Descendants(draw + "p").Count());
            Assert.Single(document.Descendants(draw + "br"));
            Assert.Equal("2", (string?)document.Descendants(draw + "bodyPr").Single().Attribute("numCol"));
            Assert.Single(document.Descendants(draw + "buChar"));
            Assert.Single(document.Descendants(draw + "buAutoNum"));
        }
        stream.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("rich" + DocumentStore.Extension(format)));
        var loaded = PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0];
        var loadedText = PowerPointSdk.GetRichText(reopened, slide.Id, original.Id);
        Assert.Empty(reopened.Compatibility);
        Assert.Equal(layout, loaded.TextBox);
        Assert.Equal(rich.PlainText, loaded.Text);
        Assert.Equal(rich.Paragraphs.Length, loadedText.Paragraphs.Length);
        for (int i = 0; i < rich.Paragraphs.Length; i++)
        {
            Assert.Equal(rich.Paragraphs[i] with { Runs = [] }, loadedText.Paragraphs[i] with { Runs = [] });
            Assert.Equal(rich.Paragraphs[i].Runs.ToArray(), loadedText.Paragraphs[i].Runs.ToArray());
        }
    }

    [Theory]
    [InlineData(SlideTextFit.ShrinkText)]
    [InlineData(SlideTextFit.GrowShape)]
    public async Task FittedRichTextKeepsTheLastParagraphInPdfAndPng(SlideTextFit fit)
    {
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(12, 12, 173, 32), PointSize: 19)
            .WithRichText(new([
                new([new("Background "), new("summary", new(Color: "#1B5784", Bold: true))], SpaceAfter: 3),
                new([new("Approved final outcome", new(Color: "#CA2019", Underline: true))], LeftIndent: 8)
            ])) with { TextBox = new(3, 2, 3, 2, Fit: fit) };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [item]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 250, 150));
        var layout = await session.LayoutAsync();
        Assert.Single(await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, "outcome"));
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72));
        using var bitmap = SKBitmap.Decode(png.ToArray());
        int bottom = -1;
        for (int y = 0; y < bitmap.Height; y++)
        for (int x = 0; x < bitmap.Width; x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            if (pixel.Red >= 155 && pixel.Green < 100 && pixel.Blue < 95) bottom = y;
        }
        Assert.True(bottom >= 15, "The final paragraph has no visible colored ink.");
        if (fit == SlideTextFit.ShrinkText) Assert.True(bottom <= 43);
        else Assert.True(bottom >= 44);
    }

    [Fact]
    public async Task ParagraphsFlowIntoTheNextColumnAndFixedFrameMarksOverflow()
    {
        var text = new SlideRichText([
            new([new("First column")], SpaceAfter: 3),
            new([new("Second column", new(Color: "#174EAD"))])
        ]);
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(8, 12, 230, 33), PointSize: 14)
            .WithRichText(text) with { TextBox = new(4, 3, 4, 3, Fit: SlideTextFit.None, Columns: 2, ColumnGap: 14) };
        var columns = new Slide(Guid.NewGuid(), "#FFFFFF", [item]);
        var fixedFrame = new Slide(Guid.NewGuid(), "#FFFFFF", [item with { Id = Guid.NewGuid(), TextBox = item.TextBox! with { Columns = 1 } }]);
        var snapshot = DocumentSession.FromDocument(new PresentationDocument(Guid.NewGuid(), [columns, fixedFrame], 250, 115)).Snapshot;
        using var first = await Render(1);
        using var second = await Render(2);
        Assert.True(HasColor(first, 120, 12, 232, 44, pixel => pixel.Blue > 135 && pixel.Red < 80));
        Assert.False(HasColor(second, 120, 12, 232, 44, pixel => pixel.Blue > 135 && pixel.Red < 80));
        Assert.True(HasColor(second, 222, 36, 239, 45, pixel => pixel.Red > 135 && pixel.Green is > 30 and < 115 && pixel.Blue < 70));

        static bool HasColor(SKBitmap bitmap, int left, int top, int right, int bottom, Predicate<SKColor> match)
        {
            for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
                if (match(bitmap.GetPixel(x, y))) return true;
            return false;
        }

        async Task<SKBitmap> Render(int page)
        {
            using var buffer = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, buffer, new PngPageOptions(PageNumber: page, Dpi: 72));
            return SKBitmap.Decode(buffer.ToArray());
        }
    }
}
