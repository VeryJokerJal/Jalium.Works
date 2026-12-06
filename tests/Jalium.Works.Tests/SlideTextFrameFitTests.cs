using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using SkiaSharp;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideTextFrameFitTests
{
    [Fact]
    public async Task EditableTextFitsAndPersistsItsRotatedFrameAsOneRevision()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(69, 42, 106, 27), "Draft",
            PointSize: 21, Fill: "#DDF3ED", Rotation: 23);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide], 720, 480));
        var text = new SlideRichText([
            new([new("Product launch summary"), new(" · May", new(Bold: true, Color: "#164C72"))], LeftIndent: 8, SpaceAfter: 3),
            new([new("Launch checklist")], Bullet: SlideBulletKind.Character, BulletCharacter: "•", LeftIndent: 16, FirstLineIndent: -8),
            new([new("Customer readiness")]),
            new([new("Approval confirmed", new(Color: "#0B5A47", Underline: true))])
        ]);
        var box = new SlideTextBox(7, 5, 11, 6, Wrap: false, Fit: SlideTextFit.GrowShape, LatinFont: "Arial", Columns: 2, ColumnGap: 15);
        var preview = PowerPointSdk.PreviewTextFit(session, slide.Id, shape.Id, text, box);

        Assert.True(preview.Bounds.Width > shape.Bounds.Width);
        Assert.True(preview.Bounds.Height > shape.Bounds.Height);
        Assert.False(preview.HasOverflow);
        Assert.Equal(1, preview.FontScale);
        Assert.Equal(shape, PowerPointSdk.GetDocument(session).Slides[0].Objects[0]);
        var anchor = Corner(shape.Bounds, shape.Rotation);
        var expandedAnchor = Corner(preview.Bounds, shape.Rotation);
        Assert.Equal(anchor.X, expandedAnchor.X, 6);
        Assert.Equal(anchor.Y, expandedAnchor.Y, 6);

        Assert.True(PowerPointSdk.SetRichText(session, slide.Id, shape.Id, text, box).Changed);
        var fitted = PowerPointSdk.GetDocument(session).Slides[0].Objects[0];
        Assert.Equal(preview.Bounds, fitted.Bounds);
        Assert.Equal(preview, PowerPointSdk.PreviewTextFit(session, slide.Id, shape.Id));
        Assert.True(session.Undo());
        Assert.Equal(shape, PowerPointSdk.GetDocument(session).Slides[0].Objects[0]);
        Assert.True(session.Redo());

        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, WorksFormat.Pptx);
        output.Position = 0;
        using (var archive = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
        using (var entry = archive.GetEntry("ppt/slides/slide1.xml")!.Open())
        {
            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            var slidePart = XDocument.Load(entry);
            var body = Assert.Single(slidePart.Descendants(a + "bodyPr"), node => node.Element(a + "spAutoFit") is not null);
            Assert.Equal("2", (string?)body.Attribute("numCol"));
        }

        output.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(output, new("Fit.pptx"));
        var roundTrip = PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0];
        Assert.Equal(SlideTextFit.GrowShape, roundTrip.TextBox?.Fit);
        Assert.Equal(preview.Bounds.Width, roundTrip.Bounds.Width, 3);
        Assert.Equal(preview.Bounds.Height, roundTrip.Bounds.Height, 3);
        var reopenedFit = PowerPointSdk.PreviewTextFit(reopened, PowerPointSdk.GetDocument(reopened).Slides[0].Id, roundTrip.Id);
        Assert.Equal(roundTrip.Bounds, reopenedFit.Bounds);
        Assert.False(reopenedFit.HasOverflow);

        static (double X, double Y) Corner(LogicalBounds bounds, double angle)
        {
            var (x, y) = SlideObjectTree.Rotate(-bounds.Width / 2, -bounds.Height / 2, angle);
            return (bounds.X + bounds.Width / 2 + x, bounds.Y + bounds.Height / 2 + y);
        }
    }

    [Fact]
    public async Task LegacyGrowShapeExtendsFillAndHitAreaBeforeAnyEdits()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(14, 12, 170, 24),
            "Overview\nKey decisions\nFinal approval", PointSize: 19, Fill: "#D5F2E7")
        {
            TextBox = new(4, 3, 4, 5, Fit: SlideTextFit.GrowShape, LatinFont: "Arial")
        };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide], 220, 135));
        var fit = PowerPointSdk.PreviewTextFit(session, slide.Id, shape.Id);
        Assert.True(fit.Bounds.Height > 60);
        Assert.Equal(shape.Id, SlideActionHitTest.Find(slide, 20, 55, 1)?.Root.Id);
        Assert.Null(SlideActionHitTest.Find(slide, 20, 124, 1));
        Assert.Equal(fit.Bounds, PowerPointSdk.FitTextFrames(slide).Objects[0].Bounds);
        Assert.Equal(shape.Bounds, PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Bounds);

        var pdf = await session.LayoutAsync();
        Assert.Single(await DocumentOutput.FindPdfAsync(pdf.FixedPagePdf, "Final approval"));
        using var output = new MemoryStream();
        await session.RenderPagePngAsync(output, new PngPageOptions(Dpi: 72));
        using var bitmap = SKBitmap.Decode(output.ToArray());
        Assert.Equal(new SKColor(0xD5, 0xF2, 0xE7), bitmap.GetPixel(177, 54));
        Assert.Equal(SKColors.White, bitmap.GetPixel(177, 124));
    }

    [Fact]
    public async Task UniformFixedAndShrinkingFramesReportTheirOverflowAndScale()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(4, 4, 81, 28),
            "This complete final sentence must fit.", PointSize: 26)
        {
            TextBox = new(4, 2, 4, 2, Wrap: false, Fit: SlideTextFit.None, LatinFont: "Arial")
        };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var fixedFit = PowerPointSdk.PreviewTextFit(session, slide.Id, shape.Id);
        Assert.Equal(shape.Bounds, fixedFit.Bounds);
        Assert.True(fixedFit.HasOverflow);
        Assert.Equal(1, fixedFit.FontScale);

        var shrinking = PowerPointSdk.PreviewTextFit(session, slide.Id, shape.Id,
            proposedTextBox: shape.TextBox with { Fit = SlideTextFit.ShrinkText });
        Assert.Equal(shape.Bounds, shrinking.Bounds);
        Assert.False(shrinking.HasOverflow);
        Assert.InRange(shrinking.FontScale, .01, .75);
    }
}
