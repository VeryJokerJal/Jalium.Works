using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class PresentationDesignLibraryTests
{
    [Theory]
    [InlineData(Format.Pptx)]
    [InlineData(Format.Works)]
    public async Task CopiesACompleteDesignAndReassignsSlidesWithoutDiscardingLocalFormatting(Format format)
    {
        await using var session = PowerPointSdk.Create();
        var addition = PowerPointSdk.AddSlideMaster(session, "Project");
        var design = PowerPointSdk.GetDesign(session)!;
        var master = Assert.Single(design.Masters);
        var content = design.Layouts.Single(item => item.Type == "obj");
        var frame = new LogicalBounds(150, 42, 120, 48);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, frame, Fill: "#6557C5");
        var image = RasterAsset.Read(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII="));
        var logo = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, frame, AssetId: image.Id);
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, frame) { Group = new("Brand", frame, [logo]) };
        PowerPointSdk.SetMasterArtwork(session, master.Id, [group], [image]);
        PowerPointSdk.SetLayoutArtwork(session, content.Id, [shape with { Id = Guid.NewGuid(), Bounds = frame with { Y = 118 } }]);

        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        PowerPointSdk.SetSlideLayout(session, slide.Id, content.Id);
        var assigned = PowerPointSdk.GetDocument(session).Slides[0];
        var title = assigned.Objects.Single(item => item.Design?.PlaceholderType == "title");
        var placeholderText = title with { Text = "Quarterly review" };
        var local = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(105, 65, 142, 23), "Independent caption");
        Apply(session, new SetSlides([assigned with { Objects = assigned.Objects.Replace(title, placeholderText).Add(local) }]));
        PowerPointSdk.MoveObjects(session, slide.Id, [title.Id], 16, 0, bypassSnapping: true);

        var copy = PowerPointSdk.AddSlideMaster(session, copyFrom: addition.MasterId);
        var copied = PowerPointSdk.GetDesign(session)!;
        var copiedMaster = copied.Masters.Single(item => item.Id == copy.MasterId);
        var copiedLayout = copied.Layouts.Single(item => item.MasterId == copy.MasterId && item.Type == content.Type);
        Assert.NotEqual(master.ThemeId, copiedMaster.ThemeId);
        Assert.NotEqual(group.Id, Assert.Single(copiedMaster.Artwork).Id);
        Assert.NotEqual(logo.Id, Assert.Single(copiedMaster.Artwork[0].Group!.Children).Id);
        Assert.Equal(group.Group!.ChildBounds, copiedMaster.Artwork[0].Group!.ChildBounds);
        Assert.Equal(logo.Bounds, copiedMaster.Artwork[0].Group!.Children[0].Bounds);
        Assert.Equal(image.Id, copiedMaster.Artwork[0].Group!.Children[0].AssetId);
        Assert.NotEqual(copied.Layouts.Single(item => item.Id == content.Id).Artwork[0].Id, Assert.Single(copiedLayout.Artwork).Id);
        Assert.Equal(content.Id, PowerPointSdk.GetDocument(session).Slides[0].Design!.LayoutId);
        PowerPointSdk.RenameSlideMaster(session, copy.MasterId, "Client");
        var duplicateLayout = PowerPointSdk.AddSlideLayout(session, copy.MasterId, copyFrom: copiedLayout.Id);
        PowerPointSdk.RenameSlideLayout(session, duplicateLayout.LayoutId, "Quarterly briefing");

        var beforeRemoval = PowerPointSdk.GetDocument(session);
        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.RemoveSlideMaster(session, master.Id));
        Assert.Throws<ArgumentException>(() => PowerPointSdk.RemoveSlideMaster(session, master.Id, content.Id));
        Assert.Same(beforeRemoval, PowerPointSdk.GetDocument(session));
        Assert.True(PowerPointSdk.RemoveSlideMaster(session, master.Id, duplicateLayout.LayoutId).Changed);
        var migrated = PowerPointSdk.GetDocument(session);
        Assert.Single(migrated.Design!.Themes);
        Assert.Equal(copy.MasterId, Assert.Single(migrated.Design.Masters).Id);
        Assert.DoesNotContain(migrated.Design.Layouts, layout => layout.MasterId == master.Id);
        Assert.Equal(duplicateLayout.LayoutId, migrated.Slides[0].Design!.LayoutId);
        CheckSlide(migrated);
        Assert.True(session.Undo());
        Assert.Same(beforeRemoval, PowerPointSdk.GetDocument(session));
        Assert.True(session.Redo());
        Assert.Same(migrated, PowerPointSdk.GetDocument(session));

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        bytes.Position = 0;
        if (format == Format.Pptx)
        {
            using var package = Pptx.Open(bytes, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package).Select(error => error.Description));
            var nativeMaster = Assert.Single(package.PresentationPart!.SlideMasterParts);
            Assert.Equal(3, nativeMaster.SlideLayoutParts.Count());
            var nativeSlide = Assert.Single(package.PresentationPart.SlideParts);
            Assert.Equal("Quarterly briefing", nativeSlide.SlideLayoutPart!.SlideLayout!.CommonSlideData!.Name!.Value);
        }
        bytes.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(bytes, new("catalog" + DocumentStore.Extension(format)));
        var restored = PowerPointSdk.GetDocument(reopened);
        Assert.Equal("Client", Assert.Single(restored.Design!.Masters).Name);
        Assert.Equal(duplicateLayout.LayoutId, restored.Slides[0].Design!.LayoutId);
        CheckSlide(restored);

        void CheckSlide(PresentationDocument document)
        {
            var saved = Assert.Single(document.Slides);
            var editedTitle = saved.Objects.Single(item => item.Id == title.Id);
            Assert.Equal("Quarterly review", editedTitle.Text);
            Assert.Equal(title.Bounds.X + 16, editedTitle.Bounds.X, 4);
            Assert.Equal((uint)0, editedTitle.Design!.PlaceholderIndex);
            Assert.False(editedTitle.Design.Inherited.HasFlag(SlideInheritedFormatting.Bounds));
            Assert.Equal(local.Text, saved.Objects.Single(item => item.Id == local.Id).Text);
            Assert.Equal(local.Bounds, saved.Objects.Single(item => item.Id == local.Id).Bounds);
            Assert.Equal(2, saved.InheritedArtwork.Length);
            var retained = document.Assets[saved.InheritedArtwork.Single(item => item.Kind == SlideObjectKind.Image).AssetId!.Value];
            Assert.Equal(image.Bytes.ToArray(), retained.Bytes.ToArray());
        }
    }

    [Fact]
    public async Task BuiltInLayoutsRemainEditableAndCanBeRemovedAtomically()
    {
        await using var session = PowerPointSdk.Create();
        var master = PowerPointSdk.AddSlideMaster(session, "Workshop");
        var second = PowerPointSdk.AddSlideMaster(session, "Portfolio");
        Assert.Equal(2, PowerPointSdk.GetDesign(session)!.Masters.Length);
        var layout = PowerPointSdk.AddSlideLayout(session, master.MasterId, "Two columns", SlideLayoutPreset.TwoContent);
        Assert.Throws<ArgumentException>(() => PowerPointSdk.RenameSlideLayout(session, layout.LayoutId, "空白"));
        Assert.Throws<ArgumentException>(() => PowerPointSdk.RenameSlideMaster(session, master.MasterId, " portfolio "));
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        PowerPointSdk.SetSlideLayout(session, slide.Id, layout.LayoutId);
        var assigned = PowerPointSdk.GetDocument(session).Slides[0];
        var columns = assigned.Objects.Where(item => item.Design?.PlaceholderType == "obj").ToArray();
        Assert.Equal(2, columns.Length);
        Assert.Equal(columns[0].Bounds.Width, columns[1].Bounds.Width);
        Assert.Equal(columns[0].Bounds.Y, columns[1].Bounds.Y);
        Assert.True(columns[0].Bounds.X + columns[0].Bounds.Width < columns[1].Bounds.X);
        Apply(session, new SetSlides([assigned with
        {
            Objects = assigned.Objects.Replace(columns[0], columns[0] with { Text = "Keep this column" })
        }]));

        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.RemoveSlideLayout(session, layout.LayoutId));
        PowerPointSdk.RemoveSlideLayout(session, layout.LayoutId, second.LayoutId);
        var rebound = PowerPointSdk.GetDocument(session);
        Assert.Equal(second.LayoutId, rebound.Slides[0].Design!.LayoutId);
        var converted = rebound.Slides[0].Objects.Single(item => item.Id == columns[0].Id);
        Assert.Equal("Keep this column", converted.Text);
        Assert.Equal(columns[0].Bounds, converted.Bounds);
        Assert.Null(converted.Design?.PlaceholderIndex);
        Assert.DoesNotContain(rebound.Design!.Layouts, item => item.Id == layout.LayoutId);
        Assert.True(session.Undo());
        Assert.Equal(layout.LayoutId, PowerPointSdk.GetDocument(session).Slides[0].Design!.LayoutId);
    }

    private static void Apply(WorksSession session, DocumentEdit edit)
    {
        var snapshot = session.GetSnapshot();
        session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "design library test", [edit]));
    }
}
