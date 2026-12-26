using Jalium.Works.Notes;

namespace Jalium.Works.Tests;

public sealed class NotesHistoryTests
{
    [Fact]
    public async Task VersionOneNotebookOpensWithoutNewArraysAndOlderLockFilesArePreserved()
    {
        var directory = Directory.CreateTempSubdirectory("works-notes-legacy-");
        try
        {
            var path = Path.Combine(directory.FullName, "old.jnotes");
            var book = Guid.NewGuid();
            var section = Guid.NewGuid();
            var page = Guid.NewGuid();
            await File.WriteAllTextAsync(path, $$"""
                {"version":1,"snapshot":{"id":"{{Guid.NewGuid()}}","revision":2,"nodes":[
                    {"id":"{{book}}","kind":0,"title":"启动"},
                    {"id":"{{section}}","kind":2,"title":"资料","parentId":"{{book}}"},
                    {"id":"{{page}}","kind":3,"title":"会议","parentId":"{{section}}"}
                ],"objects":[],"assets":[]}
                }
                """);
            await File.WriteAllTextAsync(path + ".lock", "legacy");
            using var session = await NotesSdk.OpenAsync(path);
            Assert.Empty(session.Snapshot.LockedSections);
            Assert.Empty(session.Snapshot.History);
            session.Apply(2, new SaveNotesPageVersion(page, "原件"));
            await session.SaveAsync();
            using var opened = await NotesSdk.OpenAsync(path);
            Assert.Equal("原件", Assert.Single(opened.Snapshot.History).Label);
            Assert.Equal("legacy", await File.ReadAllTextAsync(path + ".lock"));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void RestoreIsAtomicWithPreRestoreCheckpointAndExistingLinks()
    {
        using var session = NotesSdk.Create();
        var first = session.Snapshot.Nodes.Last();
        var shape = new NotesObject(Guid.NewGuid(), first.Id, new(24, 40, 400, 180), NotesText.FromText("初稿"))
        { Tags = ["核对"], SourceText = [new(NotesSourceKind.Ocr, "扫描", 1)] };
        var ink = new NotesObject(Guid.NewGuid(), first.Id, new(2, 3, 90, 70), new NotesInk([
            new(Guid.NewGuid(), "#445588", 1.25, [new(1, 2, .25f), new(3, 4, .8f)])]));
        var edit = session.Apply(0, new SetNotesObject(shape), new SetNotesObject(ink), new SaveNotesPageVersion(first.Id, "交付前"));
        var version = Assert.Single(NotesSdk.PageVersions(edit, first.Id));
        var address = NotesSdk.CreateLink(edit, new(first.Id, shape.Id));
        var current = session.Apply(edit.Revision, new SetNotesNode(first with { Title = "交付稿" }),
            new SetNotesObject(shape with { Content = NotesText.FromText("当前版本") }),
            new MoveNotesObject(ink.Id, ink.Bounds with { X = 500 }), new SetNotesObjectLayer(shape.Id, true));
        var restored = session.Apply(current.Revision, new RestoreNotesPageVersion(version.Id));
        Assert.Equal(current.Revision + 1, restored.Revision);
        Assert.Equal(first.Title, restored.Nodes.Last().Title);
        Assert.Equal(new[] { shape, ink }, restored.Objects.ToArray());
        Assert.Equal(new NotesTarget(first.Id, shape.Id), NotesSdk.ResolveLink(restored, address));
        var history = NotesSdk.PageVersions(restored, first.Id);
        Assert.Equal(2, history.Length);
        Assert.Equal("交付稿", history[0].Title);
        Assert.Equal(current.Objects.ToArray(), history[0].Objects.ToArray());
        Assert.Throws<NotesConflictException>(() => session.Apply(edit.Revision, new RestoreNotesPageVersion(history[0].Id)));
        var back = session.Apply(restored.Revision, new RestoreNotesPageVersion(history[0].Id));
        Assert.Equal(current.Objects.ToArray(), back.Objects.ToArray());
        Assert.DoesNotContain("初稿", NotesSdk.ExportPageText(back, first.Id));
        Assert.Empty(NotesSdk.Search(back, "初稿"));
    }

    [Fact]
    public void RestoreDoesNotStealAnObjectMovedToAnotherPageOrSilentlyDiscardHistory()
    {
        using var session = NotesSdk.Create();
        var first = session.Snapshot.Nodes.Last();
        var second = first with { Id = Guid.NewGuid(), Title = "另一页" };
        var obj = new NotesObject(Guid.NewGuid(), first.Id, new(0, 0, 100, 50), NotesText.FromText("记录"));
        var edit = session.Apply(0, new SetNotesNode(second), new SetNotesObject(obj),
            new SaveNotesPageVersion(first.Id, "开会前"), new MoveNotesObject(obj.Id, obj.Bounds, second.Id));
        var initial = edit.History.Single();
        Assert.Throws<NotesConflictException>(() => session.Apply(edit.Revision, new RestoreNotesPageVersion(initial.Id)));
        Assert.Same(edit, session.Snapshot);
        for (int i = 0; i < 15; i++) session.Apply(session.Snapshot.Revision, new SaveNotesPageVersion(first.Id, $"版本 {i}"));
        Assert.Throws<InvalidOperationException>(() => session.Apply(session.Snapshot.Revision, new SaveNotesPageVersion(first.Id, "已满")));
        Assert.Equal(16, session.Snapshot.History.Length);
        session.Apply(session.Snapshot.Revision, new DeleteNotesPageVersion(initial.Id));
        Assert.Equal(15, session.Snapshot.History.Length);
    }

    [Fact]
    public async Task TrashHidesWholeSubtreeUntilRestoredAcrossReopenAndPurgeHonorsExternalLinks()
    {
        var directory = Directory.CreateTempSubdirectory("works-notes-bin-");
        try
        {
            var path = Path.Combine(directory.FullName, "notes.jnotes");
            using var session = await NotesSdk.OpenOrCreateAsync(path);
            var page = session.Snapshot.Nodes.Last();
            var child = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, "待回收的子页", page.Id);
            var other = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, "保留页", page.ParentId);
            var asset = NotesAsset.Create("扫描.txt", "text/plain", "scan"u8);
            var media = new NotesObject(Guid.NewGuid(), child.Id, new(2, 3, 200, 100), new NotesAttachment(asset.Id))
            { Tags = ["采购"] };
            var link = new NotesObject(Guid.NewGuid(), other.Id, media.Bounds,
                new NotesText([new("相关资料", Target: new(child.Id, media.Id))]));
            var created = session.Apply(0, new SetNotesNode(child), new SetNotesNode(other),
                new SetNotesAsset(asset), new SetNotesObject(media), new SetNotesObject(link),
                new SaveNotesPageVersion(child.Id, "带附件的版本"));
            var address = NotesSdk.CreateLink(created, new(child.Id, media.Id));
            var deleted = session.Apply(created.Revision, new TrashNotesPage(page.Id));
            Assert.Empty(NotesSdk.Search(deleted, "子页"));
            Assert.Empty(NotesSdk.Search(deleted, "#采购"));
            Assert.Empty(NotesSdk.Search(deleted, "扫描.txt"));
            Assert.Null(deleted.HitTest(child.Id, 12, 14));
            Assert.Throws<InvalidOperationException>(() => session.Apply(deleted.Revision, new MoveNotesNode(child.Id, other.Id)));
            Assert.Throws<InvalidOperationException>(() => session.Apply(deleted.Revision, new SetNotesObject(media with { PageId = other.Id })));
            Assert.Null(NotesSdk.ResolveLink(deleted, address));
            Assert.Throws<InvalidOperationException>(() => NotesSdk.ExportPageText(deleted, child.Id));
            Assert.Contains("目标不可用", NotesSdk.ExportPageText(deleted, other.Id));
            await session.SaveAsync();
            using var reloaded = await NotesSdk.OpenAsync(path);
            Assert.Equal(page.Id, Assert.Single(NotesSdk.RecycleBin(reloaded.Snapshot)).Id);
            Assert.Throws<InvalidDataException>(() => reloaded.Apply(deleted.Revision, new PurgeNotesPage(page.Id)));
            var recovered = reloaded.Apply(deleted.Revision, new RestoreNotesPage(page.Id));
            Assert.Single(NotesSdk.Search(recovered, "#采购"));
            Assert.Equal(media.Id, NotesSdk.ResolveLink(recovered, address)?.ObjectId);
            Assert.Single(NotesSdk.PageVersions(recovered, child.Id));
            var purged = reloaded.Apply(recovered.Revision,
                new SetNotesObject(link with { Content = NotesText.FromText("已解除链接") }),
                new TrashNotesPage(page.Id), new PurgeNotesPage(page.Id));
            Assert.Empty(purged.History);
            Assert.Empty(purged.Assets);
            Assert.Single(purged.Objects);
            Assert.Empty(NotesSdk.RecycleBin(purged));
            Assert.Single(Directory.EnumerateFiles(directory.FullName));
        }
        finally { directory.Delete(true); }
    }
}
