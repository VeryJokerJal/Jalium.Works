using System.Text;
using Jalium.Works.Notes;

namespace Jalium.Works.Tests;

public sealed class NotesProtectionTests
{
    private const string Password = "temporary section test 42!";
    private const string OtherPassword = "independent second section";

    [Fact]
    public async Task PrivatePagesInkVersionsAndAssetsNeverReachTheStoreInPlaintextWhileOpen()
    {
        var directory = Directory.CreateTempSubdirectory("works-notes-protection-");
        try
        {
            string path = Path.Combine(directory.FullName, "multiple.jnotes");
            using var session = await NotesSdk.OpenOrCreateAsync(path);
            var notebook = session.Snapshot.Nodes[0];
            var secret = session.Snapshot.Nodes[1];
            var first = session.Snapshot.Nodes.Last() with { Title = "PRIVATE_PAGE" };
            var child = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, "PRIVATE_CHILD", first.Id);
            var other = new NotesNode(Guid.NewGuid(), NotesNodeKind.Section, "Public", notebook.Id);
            var otherPage = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, "Open", other.Id);
            var asset = NotesAsset.Create("PRIVATE_ASSET.txt", "text/plain", "classified attachment bytes"u8);
            var note = new NotesObject(Guid.NewGuid(), child.Id, new(50, 20, 140, 90), new NotesAttachment(asset.Id, "PRIVATE_MEMO"))
            {
                Tags = ["PRIVATE_TAG"],
                SourceText = [new(NotesSourceKind.Transcript, "PRIVATE_TRANSCRIPT", StartsAt: TimeSpan.FromSeconds(2))]
            };
            var ink = new NotesObject(Guid.NewGuid(), child.Id, new(0, 0, 100, 80),
                new NotesInk([new(Guid.NewGuid(), "#BACADE", 2, [new(5, 6, .7f)])]));
            var shared = new NotesObject(Guid.NewGuid(), otherPage.Id, note.Bounds,
                new NotesText([new("Public label", Target: new(child.Id, note.Id))]));
            var snapshot = session.Apply(0, new SetNotesNode(first), new SetNotesNode(child), new SetNotesNode(other),
                new SetNotesNode(otherPage), new SetNotesAsset(asset), new SetNotesObject(note), new SetNotesObject(ink),
                new SetNotesObject(shared), new SaveNotesPageVersion(child.Id, "PRIVATE_HISTORY"));
            var link = NotesSdk.CreateLink(snapshot, new(child.Id, note.Id));
            await session.SaveAsync();
            var locked = await session.ProtectSectionAsync(secret.Id, snapshot.Revision, Password);
            Assert.False(session.HasPendingChanges);
            Assert.Single(locked.LockedSections);
            Assert.Empty(locked.Assets);
            Assert.Empty(locked.History);
            Assert.Equal(shared, Assert.Single(locked.Objects));
            Assert.Null(locked.HitTest(child.Id, 50, 20));
            Assert.Null(NotesSdk.ResolveLink(locked, link));
            Assert.Empty(NotesSdk.Search(locked, "PRIVATE"));
            Assert.Single(NotesSdk.Search(locked, "Public label"));
            Assert.Throws<ArgumentException>(() => NotesSdk.ExportPageText(locked, first.Id));
            Assert.Contains("目标不可用", NotesSdk.ExportPageText(locked, otherPage.Id));
            await CheckStorage();
            using var second = await NotesSdk.OpenAsync(path);
            var prior = second.Snapshot;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                second.UnlockSectionAsync(secret.Id, prior.Revision, OtherPassword));
            Assert.Same(prior, second.Snapshot);
            var opened = await second.UnlockSectionAsync(secret.Id, prior.Revision, Password);
            Assert.False(second.HasPendingChanges);
            Assert.Single(opened.UnlockedSections);
            Assert.Single(opened.History);
            Assert.Equal(note.Id, NotesSdk.ResolveLink(opened, link)?.ObjectId);
            Assert.Single(NotesSdk.Search(opened, "PRIVATE_TRANSCRIPT"));
            Assert.Equal(asset.Sha256, Assert.Single(opened.Assets).Sha256);
            Assert.IsType<NotesInk>(opened.HitTest(child.Id, 12, 12)?.Content);
            Assert.Throws<InvalidOperationException>(() => NotesSdk.FromSnapshot(opened));
            string copy = Path.Combine(directory.FullName, "unsafe.jnotes");
            await Assert.ThrowsAsync<InvalidOperationException>(() => NotesSdk.SaveCopyAsync(opened, copy));
            Assert.False(File.Exists(copy));
            Assert.Throws<InvalidOperationException>(() => second.Apply(opened.Revision, new MoveNotesNode(first.Id, other.Id)));
            var edited = second.Apply(opened.Revision, new SetNotesNode(child with { Title = "PRIVATE_CHANGE" }));
            await second.SaveAsync();
            await CheckStorage();
            using (var refreshed = await NotesSdk.OpenAsync(path))
            {
                Assert.Empty(NotesSdk.Search(refreshed.Snapshot, "PRIVATE_CHANGE"));
                var unlocked = await refreshed.UnlockSectionAsync(secret.Id, refreshed.Snapshot.Revision, Password);
                Assert.Single(NotesSdk.Search(unlocked, "PRIVATE_CHANGE"));
            }
            var relocked = await second.LockSectionAsync(secret.Id, edited.Revision);
            Assert.NotEqual(prior.LockedSections.Single().Nonce, relocked.LockedSections.Single().Nonce);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                second.RemoveSectionPasswordAsync(secret.Id, relocked.Revision, OtherPassword));
            await second.RemoveSectionPasswordAsync(secret.Id, relocked.Revision, Password);
            using var plain = await NotesSdk.OpenAsync(path);
            Assert.Empty(plain.Snapshot.LockedSections);
            Assert.Single(NotesSdk.Search(plain.Snapshot, "PRIVATE_CHANGE"));
            Assert.Single(Directory.EnumerateFiles(directory.FullName));

            async Task CheckStorage()
            {
                string stored = await File.ReadAllTextAsync(path);
                Assert.DoesNotContain("PRIVATE", stored);
                Assert.DoesNotContain("#BACADE", stored);
                Assert.DoesNotContain(Password, stored);
                Assert.DoesNotContain(Convert.ToBase64String(asset.Bytes.AsSpan()), stored);
                Assert.Contains("Public label", stored);
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task EditsVersionsAndDeletionsInsideOneSectionCannotExposeAnother()
    {
        using var session = NotesSdk.Create();
        var first = session.Snapshot.Nodes[1];
        var page = session.Snapshot.Nodes.Last();
        var another = first with { Id = Guid.NewGuid(), Title = "第二组" };
        var next = page with { Id = Guid.NewGuid(), Title = "第二组计划", ParentId = another.Id };
        var secret = new NotesObject(Guid.NewGuid(), page.Id, new(1, 2, 30, 40), NotesText.FromText("内部草稿"));
        session.Apply(0, new SetNotesNode(another), new SetNotesNode(next), new SetNotesObject(secret), new TrashNotesPage(page.Id));
        await session.ProtectSectionAsync(first.Id, 1, Password);
        var pair = await session.ProtectSectionAsync(another.Id, 2, OtherPassword);
        Assert.Equal(2, pair.LockedSections.Length);
        Assert.Empty(NotesSdk.RecycleBin(pair));
        Assert.Throws<InvalidDataException>(() => session.Apply(pair.Revision, new SetNotesNode(next with { Id = Guid.NewGuid() })));
        var visible = await session.UnlockSectionAsync(first.Id, pair.Revision, Password);
        Assert.Single(NotesSdk.RecycleBin(visible));
        Assert.Empty(NotesSdk.Search(visible, "计划"));
        Assert.Throws<InvalidOperationException>(() => session.Apply(visible.Revision, new PurgeNotesPage(page.Id)));
        var recovered = session.Apply(visible.Revision, new RestoreNotesPage(page.Id));
        Assert.Single(NotesSdk.Search(recovered, "内部"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.RemoveSectionPasswordAsync(first.Id, recovered.Revision, OtherPassword));
        var unprotected = await session.RemoveSectionPasswordAsync(first.Id, recovered.Revision, Password);
        Assert.Single(unprotected.LockedSections);
        Assert.Empty(NotesSdk.Search(unprotected, "计划"));
        var last = await session.UnlockSectionAsync(another.Id, unprotected.Revision, OtherPassword);
        Assert.Single(NotesSdk.Search(last, "计划"));
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.Snapshot);
    }

    [Fact]
    public async Task InvalidAuthenticationCancellationOrStaleRevisionCannotCommit()
    {
        using var session = NotesSdk.Create();
        var section = session.Snapshot.Nodes[1];
        await Assert.ThrowsAsync<ArgumentException>(() => session.ProtectSectionAsync(section.Id, 0, "short"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ProtectSectionAsync(section.Id, 0, Password, new(true)));
        await Assert.ThrowsAsync<NotesConflictException>(() => session.ProtectSectionAsync(section.Id, 9, Password));
        var sealedCopy = await session.ProtectSectionAsync(section.Id, 0, Password);
        var original = sealedCopy.LockedSections.Single();
        var bad = Convert.FromBase64String(original.Tag);
        bad[0] ^= 1;
        using var changed = NotesSdk.FromSnapshot(sealedCopy with
        {
            LockedSections = [original with { Tag = Convert.ToBase64String(bad) }]
        });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => changed.UnlockSectionAsync(section.Id, sealedCopy.Revision, Password));
        using var different = NotesSdk.FromSnapshot(sealedCopy with { Id = Guid.NewGuid() });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => different.UnlockSectionAsync(section.Id, sealedCopy.Revision, Password));
        Assert.Single(changed.Snapshot.LockedSections);
        Assert.Empty(changed.Snapshot.UnlockedSections);
    }

    [Fact]
    public async Task ConflictingWriteDoesNotClaimToHaveProtectedTheFile()
    {
        var dir = Directory.CreateTempSubdirectory("works-notes-race-");
        try
        {
            var path = Path.Combine(dir.FullName, "draft.jnotes");
            using var original = await NotesSdk.OpenOrCreateAsync(path);
            await original.SaveAsync();
            using var later = await NotesSdk.OpenAsync(path);
            var current = original.Snapshot;
            later.Apply(0, new SetNotesNode(later.Snapshot.Nodes.Last() with { Title = "changed elsewhere" }));
            await later.SaveAsync();
            await Assert.ThrowsAsync<NotesConflictException>(() =>
                original.ProtectSectionAsync(current.Nodes[1].Id, current.Revision, Password));
            Assert.Same(current, original.Snapshot);
            using var disk = await NotesSdk.OpenAsync(path);
            Assert.Equal("changed elsewhere", disk.Snapshot.Nodes.Last().Title);
            Assert.Empty(disk.Snapshot.LockedSections);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AReferenceFromAClosedSectionSurvivesErasingTheLastStrokeOnAnotherPage()
    {
        using var session = NotesSdk.Create();
        var section = session.Snapshot.Nodes[1];
        var page = session.Snapshot.Nodes.Last();
        var other = section with { Id = Guid.NewGuid() };
        var target = page with { Id = Guid.NewGuid(), ParentId = other.Id };
        var stroke = new NotesStroke(Guid.NewGuid(), "#434343", 2, [new(1, 2, .5f)]);
        var ink = new NotesObject(Guid.NewGuid(), target.Id, new(0, 0, 18, 18), new NotesInk([stroke]));
        var source = new NotesObject(Guid.NewGuid(), page.Id, ink.Bounds,
            new NotesText([new("会议手写", Target: new(target.Id, ink.Id))]));
        session.Apply(0, new SetNotesNode(other), new SetNotesNode(target), new SaveNotesPageVersion(target.Id, "空白"),
            new SetNotesObject(ink), new SetNotesObject(source));
        var locked = await session.ProtectSectionAsync(section.Id, 1, Password);
        var version = Assert.Single(locked.History);
        Assert.Throws<InvalidOperationException>(() => session.Apply(locked.Revision, new RestoreNotesPageVersion(version.Id)));
        var erased = session.Apply(locked.Revision, new EraseNotesStrokes(ink.Id, [stroke.Id]));
        Assert.Empty(Assert.IsType<NotesInk>(Assert.Single(erased.Objects).Content).Strokes);
        Assert.Null(erased.HitTest(target.Id, 4, 4));
        var opened = await session.UnlockSectionAsync(section.Id, erased.Revision, Password);
        Assert.Contains(opened.Objects, item => item.Id == source.Id);
        var link = NotesSdk.CreateLink(opened, new(target.Id, ink.Id));
        Assert.Equal(ink.Id, NotesSdk.ResolveLink(opened, link)?.ObjectId);
    }

    [Fact]
    public async Task ClosedSectionsReserveStorageAndIdsAndOpenSectionsKeepAttachmentOwnership()
    {
        using var session = NotesSdk.Create();
        var section = session.Snapshot.Nodes[1];
        var page = session.Snapshot.Nodes.Last();
        var publicSection = section with { Id = Guid.NewGuid() };
        var otherPage = page with { Id = Guid.NewGuid(), ParentId = publicSection.Id };
        var file = NotesAsset.Create("草稿.txt", "text/plain", "content"u8);
        var item = new NotesObject(Guid.NewGuid(), page.Id, new(7, 3, 120, 100), new NotesAttachment(file.Id, "摘要"));
        session.Apply(0, new SetNotesNode(publicSection), new SetNotesNode(otherPage),
            new SetNotesAsset(file), new SetNotesObject(item), new SaveNotesPageVersion(page.Id, "第一稿"));
        var closed = await session.ProtectSectionAsync(section.Id, 1, Password);
        var envelope = Assert.Single(closed.LockedSections);
        Assert.Equal(4, envelope.Usage.Characters);
        Assert.Equal(file.Bytes.Length, envelope.Usage.AssetBytes);
        Assert.Throws<InvalidDataException>(() => session.Apply(closed.Revision, new SetNotesAsset(file)));
        using var corrupt = NotesSdk.FromSnapshot(closed with
        {
            LockedSections = [envelope with { Usage = envelope.Usage with { Characters = 0 } }]
        });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            corrupt.UnlockSectionAsync(section.Id, closed.Revision, Password));
        var visible = await session.UnlockSectionAsync(section.Id, closed.Revision, Password);
        Assert.Throws<InvalidOperationException>(() => session.Apply(visible.Revision,
            new DeleteNotesPageVersion(visible.History.Single().Id),
            new SetNotesObject(item with { Content = NotesText.FromText("已移除附件") }),
            new SetNotesObject(item with { Id = Guid.NewGuid(), PageId = otherPage.Id })));
        Assert.Same(visible, session.Snapshot);
    }

    [Fact]
    public async Task SharedAttachmentDoesNotSilentlyRemainOutsideTheProtectedSection()
    {
        using var session = NotesSdk.Create();
        var first = session.Snapshot.Nodes[1];
        var page = session.Snapshot.Nodes.Last();
        var other = first with { Id = Guid.NewGuid() };
        var next = page with { Id = Guid.NewGuid(), ParentId = other.Id };
        var asset = NotesAsset.Create("sensitive.txt", "text/plain", Encoding.UTF8.GetBytes("first page"));
        var item = new NotesObject(Guid.NewGuid(), page.Id, new(1, 2, 300, 90), new NotesAttachment(asset.Id));
        var snapshot = session.Apply(0, new SetNotesNode(other), new SetNotesNode(next),
            new SetNotesAsset(asset), new SetNotesObject(item), new SetNotesObject(item with { Id = Guid.NewGuid(), PageId = next.Id }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ProtectSectionAsync(first.Id, snapshot.Revision, Password));
        Assert.Same(snapshot, session.Snapshot);
    }
}
