using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideTransformTests
{
    [Fact]
    public async Task ResizingARotatedShapeFixesTheOppositeHandleAndCreatesOneUndoStep()
    {
        var shape = Shape(100, 100, 120, 60, rotation: 90);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));

        var edit = PowerPointSdk.ResizeObjects(session, slide.Id, [shape.Id], SlideResizeHandle.Right, 0, 36,
            bypassSnapping: true, expectedRevision: 0);

        Assert.Equal(1, edit.Revision);
        var changed = Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects);
        AssertBounds(new(82, 118, 156, 60), changed.Bounds);
        Assert.Equal(shape.Rotation, changed.Rotation);
        Assert.Equal(shape.Id, changed.Id);
        Assert.True(session.Undo());
        Assert.Equal(shape, Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects));
        Assert.False(session.Undo());
        Assert.True(session.Redo());
        Assert.Equal(changed, Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects));
    }

    [Fact]
    public async Task ProportionalResizeFromTheCenterRemainsStableInRotatedCoordinates()
    {
        var shape = Shape(100, 80, 80, 40, rotation: 30);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));

        // Move the bottom-right grip by 20 × 10 points in the shape's local frame.
        PowerPointSdk.ResizeObjects(session, slide.Id, [shape.Id], SlideResizeHandle.BottomRight,
            10 * Math.Sqrt(3) - 5, 10 + 5 * Math.Sqrt(3), preserveAspectRatio: true, fromCenter: true, bypassSnapping: true);

        var changed = Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects);
        AssertBounds(new(80, 70, 120, 60), changed.Bounds);
        Assert.Equal(30, changed.Rotation);
    }

    [Fact]
    public async Task RotatedSideGripSnapsAlongItsAxisAndReturnsTheAppliedGuide()
    {
        var shape = Shape(100, 80, 80, 40, rotation: 30);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        var view = new SlideViewSettings(SnapToGrid: false, SnapToObjects: false, SnapToGuides: true)
        {
            Guides = [new(Guid.NewGuid(), SlideGuideOrientation.Vertical, 182), new(Guid.NewGuid(), SlideGuideOrientation.Horizontal, 125)]
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]) { ViewSettings = view });
        var selection = new HashSet<Guid> { shape.Id };
        var transform = new SlideSelectionTransform(slide, selection);
        double dx = 2 * Math.Sqrt(3);

        var preview = transform.Resize(SlideResizeHandle.Right, dx, 2, false, false, new SlideSnapLayout(slide, selection, view, 960, 540, 6));

        Assert.Equal(new SlideTranslation(0, 0, VerticalGuide: 182), preview.Guides);
        Assert.Equal(182, preview.Frame.Handle(1, 0).X, precision: 9);
        var fixedGrip = transform.Frame.Handle(-1, 0);
        Assert.Equal(fixedGrip.X, preview.Frame.Handle(-1, 0).X, precision: 9);
        Assert.Equal(fixedGrip.Y, preview.Frame.Handle(-1, 0).Y, precision: 9);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.Same(shape, Assert.Single(slide.Objects));

        PowerPointSdk.ResizeObjects(session, slide.Id, [shape.Id], SlideResizeHandle.Right, dx, 2);
        AssertBounds(preview.Frame.Bounds, Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects).Bounds);
    }

    [Theory]
    [InlineData(false, 97, 41)]
    [InlineData(true, 93, 44)]
    public async Task CornerResizeUsesGridUnlessSnappingIsBypassed(bool bypass, double width, double height)
    {
        var shape = Shape(103, 79, 80, 40);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide]) { ViewSettings = new(20, 12, SnapToGrid: true) };
        await using var session = PowerPointSdk.FromDocument(deck);

        PowerPointSdk.ResizeObjects(session, slide.Id, [shape.Id], SlideResizeHandle.BottomRight, 13, 4, bypassSnapping: bypass);

        AssertBounds(new(103, 79, width, height), Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects).Bounds);
    }

    [Fact]
    public async Task MultiselectionRetainsLayersAndNestedGroupsThroughNativeTransformRoundTrips()
    {
        var leaf = Shape(120, 60, 40, 20);
        var inner = Group("Inner", leaf);
        var group = Group("Outer", inner) with { FlipHorizontal = true };
        var shape = Shape(20, 20, 40, 20);
        var untouched = Shape(255, 160, 25, 30);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape, untouched, group]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));

        Assert.True(PowerPointSdk.ResizeObjects(session, slide.Id, [group.Id, shape.Id], SlideResizeHandle.Right, 70, 0,
            bypassSnapping: true).Changed);
        var enlarged = PowerPointSdk.GetDocument(session).Slides[0].Objects;
        AssertBounds(new(20, 20, 60, 20), enlarged[0].Bounds);
        AssertBounds(new(170, 60, 60, 20), enlarged[2].Bounds);
        Assert.True(PowerPointSdk.RotateObjects(session, slide.Id, [group.Id, shape.Id], 86, snapToFifteenDegrees: true).Changed);
        var changed = PowerPointSdk.GetDocument(session).Slides[0].Objects;
        Assert.Equal([shape.Id, untouched.Id, group.Id], changed.Select(item => item.Id));
        Assert.Same(untouched, changed[1]);
        AssertBounds(new(115, -35, 60, 20), changed[0].Bounds);
        AssertBounds(new(75, 115, 60, 20), changed[2].Bounds);
        Assert.Equal(90, changed[0].Rotation);
        Assert.Equal(90, changed[2].Rotation);
        Assert.Same(group.Group, changed[2].Group);

        Assert.True(session.Undo());
        Assert.Equal(enlarged.ToArray(), PowerPointSdk.GetDocument(session).Slides[0].Objects.ToArray());
        Assert.True(session.Undo());
        Assert.Equal(slide.Objects.ToArray(), PowerPointSdk.GetDocument(session).Slides[0].Objects.ToArray());
        Assert.True(session.Redo());
        Assert.True(session.Redo());

        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == WorksFormat.Pptx)
            {
                using var native = Pptx.Open(stream, false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(error => error.Description));
            }
            stream.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new("transformed" + DocumentStore.Extension(format)));
            var restored = PowerPointSdk.GetDocument(reopened).Slides[0].Objects;
            Assert.Equal(changed.Select(item => item.Id), restored.Select(item => item.Id));
            AssertBounds(changed[0].Bounds, restored[0].Bounds);
            AssertBounds(changed[2].Bounds, restored[2].Bounds);
            Assert.Equal(90, restored[2].Rotation);
            Assert.True(restored[2].FlipHorizontal);
            var member = Assert.Single(restored[2].Group!.Children);
            Assert.Equal(inner.Id, member.Id);
            Assert.Equal(leaf.Id, Assert.Single(member.Group!.Children).Id);
            Assert.Equal(group.Group!.ChildBounds, restored[2].Group!.ChildBounds);
        }
    }

    [Fact]
    public async Task StationaryGripsAndFullTurnsDoNotRecordAnEdit()
    {
        var shape = Shape(100, 80, 80, 40, rotation: 27);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));

        Assert.False(PowerPointSdk.ResizeObjects(session, slide.Id, [shape.Id], SlideResizeHandle.Right, 0, 0).Changed);
        Assert.False(PowerPointSdk.RotateObjects(session, slide.Id, [shape.Id], 720, snapToFifteenDegrees: true).Changed);
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.ResizeObjects(session, slide.Id, [shape.Id],
            SlideResizeHandle.Bottom, 0, double.NaN));
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.False(session.Undo());
    }

    private static SlideObject Shape(double x, double y, double width, double height, double rotation = 0) =>
        new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(x, y, width, height), Rotation: rotation);

    private static SlideObject Group(string name, SlideObject member) =>
        new(Guid.NewGuid(), SlideObjectKind.Group, member.Bounds) { Group = new(name, member.Bounds, [member]) };

    private static void AssertBounds(LogicalBounds expected, LogicalBounds actual)
    {
        Assert.Equal(expected.X, actual.X, precision: 8);
        Assert.Equal(expected.Y, actual.Y, precision: 8);
        Assert.Equal(expected.Width, actual.Width, precision: 8);
        Assert.Equal(expected.Height, actual.Height, precision: 8);
    }
}
