using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Notes;

namespace Jalium.Works.Tests;

public sealed class NotesWorkspaceTests
{
    [Fact]
    public async Task MovesRetainPageObjectAndAttachmentIdentityAndPreserveSearchOrigins()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "notebooks.jnotes");
        try
        {
            var session = await NotesSdk.OpenOrCreateAsync(path);
            var original = session.Snapshot;
            var root = original.Nodes.Single(node => node.Kind == NotesNodeKind.Notebook);
            var first = original.Nodes.Single(node => node.Kind == NotesNodeKind.Page);
            var group = new NotesNode(Guid.NewGuid(), NotesNodeKind.SectionGroup, "Projects", root.Id);
            var section = new NotesNode(Guid.NewGuid(), NotesNodeKind.Section, "Field Notes", group.Id);
            var child = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, "Follow-up", first.Id);
            var asset = NotesAsset.Create("voice.txt", "text/plain", Encoding.UTF8.GetBytes("Original attachment"));
            var preview = NotesAsset.Create("preview.png", "image/png",
                Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jS2kAAAAASUVORK5CYII="));
            var attachment = new NotesObject(Guid.NewGuid(), child.Id, new(72, 44, 150, 90), new NotesAttachment(asset.Id, "Interview", preview.Id))
            {
                Tags = ["audit"],
                SourceText = [new(NotesSourceKind.Ocr, "Visible serial number", SourcePage: 2),
                    new(NotesSourceKind.Transcript, "Recording checkpoint", StartsAt: TimeSpan.FromSeconds(17))]
            };
            var origin = new NotesObject(Guid.NewGuid(), first.Id, new(42, 32, 320, 180), new NotesText(
                [new("Ship sample", NotesBlockKind.Task, true), new("See recording", Target: new(child.Id, attachment.Id))]));
            var committed = session.Apply(0, new SetNotesNode(group), new SetNotesNode(section), new SetNotesNode(child),
                new SetNotesAsset(asset), new SetNotesAsset(preview), new SetNotesObject(attachment), new SetNotesObject(origin));
            string link = NotesSdk.CreateLink(committed, new(child.Id, attachment.Id));
            string pageLink = NotesSdk.CreateLink(committed, new(first.Id));
            var moved = session.Apply(committed.Revision, new MoveNotesNode(first.Id, section.Id),
                new MoveNotesObject(attachment.Id, attachment.Bounds, first.Id));
            Assert.Equal(new NotesTarget(first.Id, attachment.Id), NotesSdk.ResolveLink(moved, link));
            Assert.Equal(new NotesTarget(first.Id), NotesSdk.ResolveLink(moved, pageLink));
            Assert.Equal(first.Id, moved.Nodes.Single(node => node.Id == child.Id).ParentId);
            Assert.Contains("- [x] Ship sample", NotesSdk.ExportPageText(moved, first.Id));
            await session.SaveAsync();
            Assert.False(session.HasPendingChanges);
            var reopened = (await NotesSdk.OpenAsync(path)).Snapshot;
            Assert.Equal(moved.Revision, reopened.Revision);
            Assert.Equal(new NotesTarget(first.Id, attachment.Id), NotesSdk.ResolveLink(reopened, link));
            Assert.Equal(asset.Sha256, reopened.Assets.Single(item => item.Id == asset.Id).Sha256);
            Assert.Equal(preview.Sha256, reopened.Assets.Single(item => item.Id == preview.Id).Sha256);
            Assert.Equal(attachment.Id, Assert.Single(NotesSdk.Search(reopened, "#audit")).Target.ObjectId);
            var ocr = Assert.Single(NotesSdk.Search(reopened, "serial"));
            Assert.Equal((NotesSearchKind.Ocr, 2, 8), (ocr.Kind, ocr.SourcePage, ocr.Offset));
            var transcription = Assert.Single(NotesSdk.Search(reopened, "checkpoint"));
            Assert.Equal(TimeSpan.FromSeconds(17), transcription.StartsAt);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void GeometryLayeringAndInkEraseAreTargetedAndRejectCyclesAtomically()
    {
        var session = NotesSdk.Create();
        Guid page = session.Snapshot.Nodes.Single(node => node.Kind == NotesNodeKind.Page).Id;
        var topPage = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, "Child", page);
        var box = new NotesBounds(20, 20, 100, 105);
        var text = new NotesObject(Guid.NewGuid(), page, box, NotesText.FromText("Plan"));
        var primary = new NotesStroke(Guid.NewGuid(), "#224466", 3, [new(1, 2, .12f), new(5, 9, .8f)]);
        var secondary = new NotesStroke(Guid.NewGuid(), "#884422", 3, [new(12, 15, 1)]);
        var ink = new NotesObject(Guid.NewGuid(), page, box, new NotesInk([primary, secondary]));
        var revision = session.Apply(0, new SetNotesNode(topPage), new SetNotesObject(text), new SetNotesObject(ink));
        Assert.Equal(ink.Id, revision.HitTest(page, 32, 32)?.Id);
        Assert.Null(revision.HitTest(page, 120, 32));
        Assert.Throws<InvalidDataException>(() => session.Apply(revision.Revision, new MoveNotesObject(ink.Id, box with { X = 27 }),
            new MoveNotesNode(page, topPage.Id)));
        Assert.Same(revision, session.Snapshot);
        Assert.Throws<NotesConflictException>(() => session.Apply(0, new SetNotesObjectLayer(text.Id, true)));
        var edited = session.Apply(revision.Revision, new SetNotesObjectLayer(text.Id, true),
            new EraseNotesStrokes(ink.Id, [primary.Id]), new MoveNotesObject(ink.Id, box with { X = 110 }));
        Assert.Equal(text.Id, edited.HitTest(page, 118, 40)?.Id);
        Assert.Equal(ink.Id, edited.HitTest(page, 128, 40)?.Id);
        Assert.Equal(secondary, Assert.Single(Assert.IsType<NotesInk>(edited.HitTest(page, 128, 40)?.Content).Strokes));
        Assert.Equal(box, edited.Objects.Single(item => item.Id == text.Id).Bounds);
    }

    [Fact]
    public async Task InkEditsKeepUnselectedPageCoordinatesColorsAndPressureAfterReopen()
    {
        var session = NotesSdk.Create();
        Guid page = session.Snapshot.Nodes.Single(node => node.Kind == NotesNodeKind.Page).Id;
        Guid objectId = Guid.NewGuid();
        var primary = new NotesStroke(Guid.NewGuid(), "#367D60", 4, [new(10.5, 20.25, .17f), new(32, 21, .81f)]);
        var secondary = new NotesStroke(Guid.NewGuid(), "#612B90", 7, [new(110, 200, .42f)]);
        var linkedCard = new NotesObject(Guid.NewGuid(), page, new(40, 20, 110, 80),
            new NotesText([new("Review mark", Target: new(page, objectId))]));
        var original = session.Apply(0, new SetNotesObject(new(objectId, page, new(0, 0, 120, 220), new NotesInk([primary, secondary]))),
            new SetNotesObject(linkedCard));
        string link = NotesSdk.CreateLink(original, new(page, objectId));

        var moved = primary with { Points = [new(230, 75, .17f), new(333, 76, .81f)], Color = "#FFFFFF" };
        var transformed = session.Apply(original.Revision, new TransformNotesStrokes(objectId, [moved]));
        var item = transformed.Objects.Single(value => value.Id == objectId);
        var strokes = Assert.IsType<NotesInk>(item.Content).Strokes;
        Assert.Equal(primary.Color, strokes[0].Color);
        Assert.Equal(moved.Points.ToArray(), PointsOnPage(item, strokes[0]));
        Assert.Equal(secondary.Points.ToArray(), PointsOnPage(item, strokes[1]));
        Assert.Throws<InvalidDataException>(() => session.Apply(transformed.Revision,
            new EraseNotesStrokes(objectId, [secondary.Id]), new TransformNotesStrokes(objectId, [moved with { Points = [new(-1, 1, 1)] }])));
        Assert.Same(transformed, session.Snapshot);
        var erased = session.Apply(transformed.Revision, new EraseNotesStrokes(objectId, [primary.Id]));
        var remaining = erased.Objects.Single(value => value.Id == objectId);
        Assert.Equal(secondary.Points.ToArray(), PointsOnPage(remaining, Assert.Single(Assert.IsType<NotesInk>(remaining.Content).Strokes)));

        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.jnotes");
        try
        {
            await NotesSdk.SaveCopyAsync(erased, path);
            var reopened = await NotesSdk.OpenAsync(path);
            var restored = reopened.Snapshot.Objects.Single(value => value.Id == objectId);
            Assert.Equal(secondary.Points.ToArray(), PointsOnPage(restored, Assert.Single(Assert.IsType<NotesInk>(restored.Content).Strokes)));
            var cleared = reopened.Apply(reopened.Snapshot.Revision, new EraseNotesStrokes(objectId, [secondary.Id]));
            Assert.Equal(new NotesTarget(page, objectId), NotesSdk.ResolveLink(cleared, link));
            Assert.Empty(Assert.IsType<NotesInk>(cleared.Objects.Single(value => value.Id == objectId).Content).Strokes);
        }
        finally { File.Delete(path); }

        static NotesInkPoint[] PointsOnPage(NotesObject item, NotesStroke stroke) =>
            [.. stroke.Points.Select(point => point with { X = point.X + item.Bounds.X, Y = point.Y + item.Bounds.Y })];
    }

    [Fact]
    public async Task InkRecognizerReceivesOnlyExplicitStrokesFromTheCapturedRevision()
    {
        var session = NotesSdk.Create();
        Guid page = session.Snapshot.Nodes.Single(node => node.Kind == NotesNodeKind.Page).Id;
        Guid objectId = Guid.NewGuid();
        var stroke = new NotesStroke(Guid.NewGuid(), "#367D60", 3.5, [new(154.5, 281.125, .4f), new(220, 303.5, .92f)]);
        var hidden = stroke with { Id = Guid.NewGuid(), Points = [new(400, 420, .8f)] };
        var snapshot = session.Apply(0, new AddNotesInkStroke(objectId, page, stroke), new AddNotesInkStroke(Guid.NewGuid(), page, hidden));
        var host = new SampleInkRecognizer();
        var reference = new NotesStrokeReference(objectId, stroke.Id);
        var recognized = await NotesSdk.RecognizeInkAsync(snapshot, page, [reference], NotesInkRecognitionKind.Mathematics, "de-de", host);
        Assert.Equal("x²", recognized.Value);
        Assert.Equal((snapshot.Id, page, snapshot.Revision, "de-DE", NotesInkRecognitionKind.Mathematics),
            (recognized.Request.WorkspaceId, recognized.Request.PageId, recognized.Request.Revision, recognized.Request.Language, recognized.Request.Kind));
        var sent = Assert.Single(recognized.Request.Samples);
        Assert.Equal(reference, sent.Reference);
        Assert.Equal(stroke.Points.ToArray(), sent.Stroke.Points.ToArray());
        Assert.Equal(1, host.Calls);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await NotesSdk.RecognizeInkAsync(snapshot, page, [new(objectId, hidden.Id)], NotesInkRecognitionKind.Text, "en-US", host));
        Assert.Equal(1, host.Calls);
    }

    private sealed class SampleInkRecognizer : INotesInkRecognizer
    {
        public int Calls { get; private set; }
        public ValueTask<string?> RecognizeAsync(NotesInkRecognitionRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult<string?>("x²");
        }
    }

    [Fact]
    public async Task ConcurrentStoreWritesRejectStaleSnapshotsAndCorruptAssetBytes()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "local.jnotes");
        try
        {
            var fresh = await NotesSdk.OpenOrCreateAsync(path);
            await fresh.SaveAsync();
            var a = await NotesSdk.OpenAsync(path);
            var b = await NotesSdk.OpenAsync(path);
            var page = a.Snapshot.Nodes.Single(node => node.Kind == NotesNodeKind.Page);
            var original = NotesAsset.Create("manual.txt", "text/plain", [1, 2, 3, 4]);
            var invalid = original with { Bytes = [1, 2, 3, 5] };
            Assert.Throws<InvalidDataException>(() => a.Apply(a.Snapshot.Revision, new SetNotesAsset(invalid)));
            a.Apply(0, new SetNotesNode(page with { Title = "First change" }), new SetNotesAsset(original));
            b.Apply(0, new SetNotesNode(page with { Title = "Second change" }));
            await a.SaveAsync();
            await Assert.ThrowsAsync<NotesConflictException>(() => b.SaveAsync());
            Assert.True(b.HasPendingChanges);
            Assert.Equal("First change", (await NotesSdk.OpenAsync(path)).Snapshot.Nodes.Single(node => node.Id == page.Id).Title);
            await Assert.ThrowsAsync<NotesConflictException>(() => NotesSdk.SaveCopyAsync(b.Snapshot, path));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
