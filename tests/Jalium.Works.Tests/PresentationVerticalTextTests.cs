using System.Collections.Immutable;
using System.IO.Compression;
using System.Numerics;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationVerticalTextTests
{
    private static readonly SlideObject Shape = new(Guid.NewGuid(), SlideObjectKind.Text, new(20, 30, 100, 150), PointSize: 10);

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task EditableBodyDirectionsRetainTheirNativeTokensAndText(WorksFormat format)
    {
        var directions = Enum.GetValues<SlideTextDirection>();
        var shapes = directions.Select(direction => Shape with
        {
            Id = Guid.NewGuid(), TextBox = new(3, 7, 13, 17, Columns: 2, ColumnGap: 9)
            {
                Direction = direction, RightToLeftColumns = direction != SlideTextDirection.Horizontal
            }
        }).Select(shape => shape.WithRichText(SlideRichText.FromPlainText("春季 ABC\n明細"))).ToImmutableArray();
        await using var host = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [new Slide(Guid.NewGuid(), null, shapes)]));
        using var saved = new MemoryStream();
        await host.SaveCopyAsync(saved, format);
        saved.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using var zip = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true);
            using var xml = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            var bodies = XElement.Load(xml).Descendants(a + "bodyPr").ToArray();
            Assert.Equal(new string?[] { null, "vert", "vert270", "eaVert", "mongolianVert", "wordArtVert", "wordArtVertRtl" },
                bodies.Select(body => (string?)body.Attribute("vert")));
            Assert.Equal(new string?[] { null, "1", "1", "1", "1", "1", "1" }, bodies.Select(body => (string?)body.Attribute("rtlCol")));
        }
        saved.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(saved, new("direction" + DocumentStore.Extension(format)));
        var actual = PowerPointSdk.GetDocument(opened).Slides[0].Objects;
        Assert.Equal(directions, actual.Select(item => item.TextBox!.Direction));
        Assert.All(actual, item =>
        {
            Assert.Equal("春季 ABC\n明細", item.Text);
            Assert.Equal(2, item.TextBox!.Columns);
            Assert.Equal(item.TextBox.Direction != SlideTextDirection.Horizontal, item.TextBox.RightToLeftColumns);
        });
    }

    [Theory]
    [InlineData(SlideTextDirection.EastAsianVertical, "tb-rl")]
    [InlineData(SlideTextDirection.MongolianVertical, "tb-lr")]
    public async Task OpenDocumentWritingModeKeepsEditableContentAndAutoGrowth(SlideTextDirection direction, string writingMode)
    {
        var item = (Shape with
        {
            TextBox = new(Fit: SlideTextFit.GrowShape) { Direction = direction }
        }).WithRichText(SlideRichText.FromPlainText("縦書き ABC"));
        await using var host = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [new Slide(Guid.NewGuid(), null, [item])]));
        using var saved = new MemoryStream();
        await host.SaveCopyAsync(saved, WorksFormat.Odp);
        saved.Position = 0;
        using (var zip = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true))
        using (var xml = zip.GetEntry("content.xml")!.Open())
        {
            XNamespace style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
            XNamespace draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
            var graphic = XElement.Load(xml).Descendants(style + "graphic-properties")
                .Single(properties => properties.Attribute(style + "writing-mode") is not null);
            Assert.Equal(writingMode, (string?)graphic.Attribute(style + "writing-mode"));
            Assert.Equal("true", (string?)graphic.Attribute(draw + "auto-grow-width"));
        }
        saved.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(saved, new("vertical.odp"));
        var actual = Assert.Single(PowerPointSdk.GetDocument(opened).Slides[0].Objects);
        Assert.Equal(item.Text, actual.Text);
        Assert.Equal(direction, actual.TextBox!.Direction);
        Assert.Equal(SlideTextFit.GrowShape, actual.TextBox.Fit);
    }

    [Theory]
    [InlineData(SlideTextDirection.Rotate90, 1, 1)]
    [InlineData(SlideTextDirection.Rotate270, -1, -1)]
    [InlineData(SlideTextDirection.MongolianVertical, 1, -1)]
    public void RotatedDirectionsUseAsymmetricInsetsAndTheNativeParagraphOrder(SlideTextDirection direction, int progression, int order)
    {
        var box = new SlideTextBox(3, 7, 13, 17, Wrap: false, Fit: SlideTextFit.None) { Direction = direction };
        var layout = SlideRichTextLayout.Layout(Shape, box, SlideRichText.FromPlainText("One\nTwo"), Measure);
        Assert.False(layout.Overflow);
        Assert.Equal(new(23, 37, 84, 126), layout.Bounds);
        Assert.Equal(new(0, 0, 126, 84), layout.FlowBounds);
        Assert.Equal(progression, layout.FlowTransform.M12);
        var first = Position(layout, 0);
        var second = Position(layout, 1);
        Assert.Equal(progression == 1 ? 37f : 163f, first.Y);
        Assert.Equal(order, Math.Sign(first.X - second.X));
    }

    [Fact]
    public void MixedVerticalTextKeepsUprightGraphemesAndShapesSidewaysWordsTogether()
    {
        var box = new SlideTextBox { Direction = SlideTextDirection.EastAsianVertical, Fit = SlideTextFit.None };
        var layout = SlideRichTextLayout.Layout(Shape, box, SlideRichText.FromPlainText("春\uFE00ABC字\n甲"), Measure);
        Assert.Equal(["春\uFE00", "ABC", "字", "甲"], layout.Lines.Select(line => line.Measure.Content));
        Assert.Equal([true, false, true, true], layout.Lines.Select(line => line.PhysicalCoordinates));
        Assert.True(Position(layout, 0).Y < Position(layout, 1).Y);
        Assert.True(Position(layout, 2).Y > Position(layout, 1).Y);
        Assert.True(Position(layout, 3).X < Position(layout, 0).X);
        Assert.True(UnicodeVerticalOrientation.IsUpright("7\u20DD"));

        var mongolian = SlideRichTextLayout.Layout(Shape, box with { Direction = SlideTextDirection.MongolianVertical },
            SlideRichText.FromPlainText("春ABC\n甲"), Measure);
        Assert.Equal([true, false, true], mongolian.Lines.Select(line => line.PhysicalCoordinates));
        Assert.True(Position(mongolian, 2).X > Position(mongolian, 0).X);

        var stacked = SlideRichTextLayout.Layout(Shape, box with { Direction = SlideTextDirection.Stacked },
            SlideRichText.FromPlainText("A\u0301B\nC"), Measure);
        Assert.Equal(["A\u0301", "B", "C"], stacked.Lines.Select(line => line.Measure.Content));
        Assert.All(stacked.Lines, line => Assert.True(line.PhysicalCoordinates));
        Assert.True(Position(stacked, 2).X > Position(stacked, 0).X);

        var wrapped = SlideRichTextLayout.Layout(Shape with { Bounds = new(20, 30, 100, 72) },
            box with { Direction = SlideTextDirection.StackedRightToLeft }, SlideRichText.FromPlainText("春季ABC秋冬"), Measure);
        Assert.False(wrapped.Overflow);
        for (int index = 1; index <= 4; index++) Assert.Equal(Position(wrapped, 0).X, Position(wrapped, index).X);
        Assert.True(Position(wrapped, 5).X < Position(wrapped, 0).X);
    }

    [Fact]
    public void VerticalAutoFitUsesPhysicalAxesAndReversedColumnsKeepLogicalOrder()
    {
        var shape = Shape with { Bounds = new(5, 7, 18, 48) };
        var box = new SlideTextBox(2, 3, 4, 5, Wrap: false, Fit: SlideTextFit.None)
        {
            Direction = SlideTextDirection.Rotate90
        };
        var text = SlideRichText.FromPlainText("Long sideways line\nExtra paragraph");
        Assert.True(SlideRichTextLayout.Layout(shape, box, text, Measure).Overflow);
        var shrunk = SlideRichTextLayout.Layout(shape, box with { Fit = SlideTextFit.ShrinkText }, text, Measure);
        Assert.False(shrunk.Overflow);
        Assert.InRange(shrunk.FontScale, .01, .9);
        Assert.Equal(box.ContentBounds(shape.Bounds), shrunk.Bounds);
        var grown = SlideRichTextLayout.Layout(shape, box with { Fit = SlideTextFit.GrowShape }, text, Measure);
        Assert.False(grown.Overflow);
        Assert.True(grown.Bounds.Width > shrunk.Bounds.Width);
        Assert.True(grown.Bounds.Height > shrunk.Bounds.Height);
        Assert.Equal((shrunk.Bounds.X, shrunk.Bounds.Y), (grown.Bounds.X, grown.Bounds.Y));

        var columns = box with { Columns = 2, ColumnGap = 4, RightToLeftColumns = true };
        var flow = SlideRichTextLayout.Layout(shape with { Bounds = new(5, 7, 23, 110) }, columns,
            SlideRichText.FromPlainText("One\nTwo"), Measure);
        Assert.Equal(["One", "Two"], flow.Lines.Select(line => line.Measure.Content));
        Assert.True(Position(flow, 0).Y > Position(flow, 1).Y);
    }

    private static SlideTextMeasurement<string> Measure(IReadOnlyList<SlideTextRun> runs, double scale)
    {
        string text = string.Concat(runs.Select(run => run.Text));
        return new(text, System.Globalization.StringInfo.ParseCombiningCharacters(text).Length * 10 * scale, 8 * scale, 12 * scale);
    }

    private static Vector2 Position(SlideTextLayoutResult<string> layout, int index)
    {
        var line = layout.Lines[index];
        return Vector2.Transform(new((float)line.Left, (float)line.Top), layout.TransformFor(line));
    }
}
