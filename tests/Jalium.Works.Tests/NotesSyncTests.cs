using System.Text;
using Jalium.Works.Notes;

namespace Jalium.Works.Tests;

public sealed class NotesSyncTests
{
    [Fact]
    public async Task IncrementalChangesReconstructObjectsHistoryAndLayersWithoutResendingTheOriginal()
    {
        using var session = NotesSdk.Create();
        var page = session.Snapshot.Nodes.Last();
        var asset = NotesAsset.Create("收据.bin", "application/octet-stream", new byte[145000]);
        var attachment = new NotesObject(Guid.NewGuid(), page.Id, new(310, 12, 280, 120), new NotesAttachment(asset.Id));
        var field = new NotesObject(Guid.NewGuid(), page.Id, new(42, 40, 500, 135), NotesText.FromText("原计划"));
        var basis = session.Apply(0, new SetNotesAsset(asset), new SetNotesObject(field), new SetNotesObject(attachment));
        var next = session.Apply(1, new SaveNotesPageVersion(page.Id, "清单"), new SetNotesObjectLayer(field.Id, true),
            new SetNotesObject(field with { Content = NotesText.FromText("周末交货") }), new SetNotesNode(page with { Title = "交期" }));

        var delta = NotesSdk.ExportChanges(basis, next);
        Assert.True(delta.Length < 5000);
        Assert.DoesNotContain("application/octet-stream", Encoding.UTF8.GetString(delta));
        await WithNotebook(basis, async path =>
        {
            using var other = await NotesSdk.OpenAsync(path);
            var restored = NotesSdk.ApplyChanges(other.Snapshot, delta);
            Assert.Same(other.Snapshot.Assets[0], restored.Assets[0]);
            Assert.Equal(field.Id, restored.Objects.Last().Id);
            Assert.Equal("交期", restored.Nodes.Last().Title);
            Assert.Equal("周末交货", Assert.IsType<NotesText>(restored.Objects.Last().Content).Blocks.Single().Text);
            Assert.Equal("清单", Assert.Single(restored.History).Label);
            Assert.Equal(delta, NotesSdk.ExportChanges(other.Snapshot, restored));
            Assert.False(other.HasPendingChanges);
        });
        Assert.Throws<NotesConflictException>(() => NotesSdk.ApplyChanges(next, delta));
        var wrongBase = basis with { Nodes = basis.Nodes.Replace(page, page with { Title = "相同修订号，内容不同" }) };
        Assert.Throws<NotesConflictException>(() => NotesSdk.ApplyChanges(wrongBase, delta));
        Assert.Throws<InvalidDataException>(() => NotesSdk.ApplyChanges(basis, delta[..^3]));
        Assert.Throws<InvalidDataException>(() =>
            NotesSdk.ApplyChanges(basis, Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(delta).Replace("resultDigest\":\"", "resultDigest\":\"0"))));
        Assert.Throws<NotesConflictException>(() => NotesSdk.ExportChanges(next, basis));
        Assert.Same(next, session.Snapshot);
    }

    [Fact]
    public async Task DisjointEditsCombineInOneRevisionAndACleanPeerCanRefreshWithoutRewritingTheFile()
    {
        var (basis, a, b) = Pair();
        await WithNotebook(basis, async path =>
        {
            using var local = await NotesSdk.OpenAsync(path);
            using var incoming = await NotesSdk.OpenAsync(path);
            using var reader = await NotesSdk.OpenAsync(path);
            var ours = local.Apply(1, SetText(a, "本机批注"), new SaveNotesPageVersion(a.PageId, "本机"));
            incoming.Apply(1, SetText(b, "文件批注"), new SetNotesObjectLayer(b.Id, false), new SaveNotesPageVersion(b.PageId, "文件"));
            await incoming.SaveAsync();
            await Assert.ThrowsAsync<NotesConflictException>(() => local.SaveAsync());
            var bytes = await File.ReadAllBytesAsync(path);
            var plan = await local.ReviewSyncAsync();
            Assert.True(plan.HasIncomingChanges);
            Assert.Equal(0, plan.ConflictCount);
            Assert.Equal(NotesSyncOrigin.Both, Assert.Single(plan.Pages).Origin);
            Assert.Same(ours, local.Snapshot);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            var events = 0;
            local.Changed += (_, _) => events++;
            await Assert.ThrowsAsync<NotesConflictException>(() => reader.AcceptSyncAsync(plan));
            var next = await local.AcceptSyncAsync(plan);
            Assert.Single(next.Nodes, n => n.Kind == NotesNodeKind.Page);
            Assert.Equal(3, next.Revision);
            Assert.Equal(1, events);
            Assert.Equal(2, next.History.Length);
            Assert.Equal(b.Id, next.Objects.First().Id);
            Assert.Equal("本机批注", Value(next, a.Id));
            Assert.Equal("文件批注", Value(next, b.Id));
            Assert.False(local.HasPendingChanges);
            await Assert.ThrowsAsync<NotesConflictException>(() => local.AcceptSyncAsync(plan));
            var saved = await File.ReadAllBytesAsync(path);
            var refreshed = await reader.AcceptSyncAsync(await reader.ReviewSyncAsync());
            Assert.Equal(next.Revision, refreshed.Revision);
            Assert.Equal(saved, await File.ReadAllBytesAsync(path));
            var unchanged = await local.ReviewSyncAsync();
            Assert.False(unchanged.HasIncomingChanges);
            Assert.Same(next, await local.AcceptSyncAsync(unchanged));
            Assert.Equal(1, events);
        });
    }

    [Fact]
    public async Task ConflictingEditsKeepTwoIndependentPagesWithSelfLinksAndOneOriginalAttachment()
    {
        var (basis, a, b) = Pair();
        var asset = NotesAsset.Create("报价单", "application/octet-stream", [8, 9, 10]);
        var image = new NotesObject(Guid.NewGuid(), a.PageId, new(42, 400, 360, 100), new NotesAttachment(asset.Id));
        var link = b with { Content = new NotesText([new("前往说明", Target: new(a.PageId, a.Id))]) };
        basis = basis with { Objects = [a, link, image], Assets = [asset] };
        await WithNotebook(basis, async path =>
        {
            using var local = await NotesSdk.OpenAsync(path);
            using var other = await NotesSdk.OpenAsync(path);
            local.Apply(1, SetText(a, "本机修改"), new SaveNotesPageVersion(a.PageId, "本地版本"));
            using var grant = local.SharePage(2, a.PageId, NotesShareRights.Text);
            other.Apply(1, SetText(a, "外部修改"), new SaveNotesPageVersion(a.PageId, "另一版本"));
            await other.SaveAsync();
            var review = await local.ReviewSyncAsync();
            var conflict = Assert.Single(review.Pages);
            Assert.Equal(NotesSyncOrigin.Conflict, conflict.Origin);
            Assert.Equal(1, review.ConflictCount);
            Assert.NotNull(conflict.CopyPageId);
            var copy = conflict.CopyPageId!.Value;
            Assert.DoesNotContain(local.Snapshot.Nodes, n => n.Id == copy);
            var next = await local.AcceptSyncAsync(review);
            Assert.Equal("外部修改", Value(next, a.Id));
            var duplicate = next.Objects.Where(o => o.PageId == copy).ToArray();
            Assert.Equal(3, duplicate.Length);
            Assert.NotEqual(a.Id, duplicate[0].Id);
            Assert.Equal("本机修改", Value(next, duplicate[0].Id));
            Assert.Equal(new NotesTarget(copy, duplicate[0].Id), ((NotesText)duplicate[1].Content).Blocks.Single().Target);
            Assert.Single(next.Assets);
            Assert.Equal("本地版本", Assert.Single(NotesSdk.PageVersions(next, copy)).Label);
            Assert.Equal("另一版本", Assert.Single(NotesSdk.PageVersions(next, a.PageId)).Label);
            Assert.Throws<NotesConflictException>(() => grant.ReadText());
            using var opened = await NotesSdk.OpenAsync(path);
            Assert.Equal("本机修改", Value(opened.Snapshot, duplicate[0].Id));
            opened.Apply(next.Revision, SetText(duplicate[0], "独立编辑"));
            Assert.Equal("外部修改", Value(opened.Snapshot, a.Id));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RemovalAndConcurrentEditKeepTheEditedPageRecoverable(bool removeLocal, bool purge)
    {
        var (basis, a, _) = Pair();
        await WithNotebook(basis, async path =>
        {
            using var local = await NotesSdk.OpenAsync(path);
            using var other = await NotesSdk.OpenAsync(path);
            var removing = removeLocal ? local : other;
            var editing = removeLocal ? other : local;
            removing.Apply(1, new TrashNotesPage(a.PageId));
            if (purge) removing.Apply(2, new PurgeNotesPage(a.PageId));
            editing.Apply(1, SetText(a, "保留这次编辑"));
            await other.SaveAsync();
            var plan = await local.ReviewSyncAsync();
            var conflict = Assert.Single(plan.Pages);
            Assert.Equal(NotesSyncOrigin.Conflict, conflict.Origin);
            var result = await local.AcceptSyncAsync(plan);
            var match = Assert.Single(NotesSdk.Search(result, "保留这次编辑"));
            Assert.Equal(conflict.CopyPageId, match.Target.PageId);
            Assert.NotEqual(a.PageId, match.Target.PageId);
            Assert.Equal(!purge, NotesSdk.RecycleBin(result).Any(n => n.Id == a.PageId));
            if (!purge)
            {
                var restored = local.Apply(result.Revision, new RestoreNotesPage(a.PageId));
                Assert.Equal("说明", Value(restored, a.Id));
            }
        });
    }

    [Fact]
    public async Task OldPlansAndCanceledApprovalsNeverAdvanceTheSessionOrReplaceASubsequentSave()
    {
        var (basis, a, b) = Pair();
        await WithNotebook(basis, async path =>
        {
            using var local = await NotesSdk.OpenAsync(path);
            using var other = await NotesSdk.OpenAsync(path);
            other.Apply(1, SetText(b, "新日程"));
            await other.SaveAsync();
            var first = await local.ReviewSyncAsync();
            var ourEdit = local.Apply(1, SetText(a, "本机备注"));
            await Assert.ThrowsAsync<NotesConflictException>(() => local.AcceptSyncAsync(first));
            var second = await local.ReviewSyncAsync();
            other.Apply(2, SetText(b, "临时变更"));
            await other.SaveAsync();
            var bytes = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsAsync<NotesConflictException>(() => local.AcceptSyncAsync(second));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.ReviewSyncAsync(new(true)));
            var last = await local.ReviewSyncAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.AcceptSyncAsync(last, new(true)));
            Assert.Same(ourEdit, local.Snapshot);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.True(local.HasPendingChanges);
            var merged = await local.AcceptSyncAsync(last);
            Assert.Equal("本机备注", Value(merged, a.Id));
            Assert.Equal("临时变更", Value(merged, b.Id));
            local.Apply(merged.Revision, SetText(a, "提交后继续编辑"));
            await local.SaveAsync();
            using var read = await NotesSdk.OpenAsync(path);
            Assert.Equal("提交后继续编辑", Value(read.Snapshot, a.Id));
        });
    }

    [Fact]
    public async Task ChangeSetAndLocalDraftCanMergeButAnotherWorkspaceCannotReplaceThem()
    {
        var (basis, a, b) = Pair();
        using var sender = NotesSdk.FromSnapshot(basis);
        var sent = sender.Apply(1, SetText(a, "已发出"));
        var delta = NotesSdk.ExportChanges(basis, sent);
        await WithNotebook(basis, async path =>
        {
            using var local = await NotesSdk.OpenAsync(path);
            local.Apply(1, SetText(b, "本地起草"));
            var plan = await local.ReviewChangesAsync(delta);
            var merged = await local.AcceptSyncAsync(plan);
            Assert.Equal("已发出", Value(merged, a.Id));
            Assert.Equal("本地起草", Value(merged, b.Id));
            await Assert.ThrowsAsync<NotesConflictException>(() => local.ReviewChangesAsync(delta));
            using var saved = await NotesSdk.OpenAsync(path);
            Assert.Equal("本地起草", Value(saved.Snapshot, b.Id));
            var other = Pair().Item1;
            string replacement = Path.Combine(Path.GetDirectoryName(path)!, "其他.jnotes");
            await NotesSdk.SaveCopyAsync(other, replacement);
            File.Move(replacement, path, true);
            await Assert.ThrowsAsync<NotesConflictException>(() => local.ReviewSyncAsync());
            Assert.Same(merged, local.Snapshot);
        });
    }

    [Fact]
    public async Task ProtectedContentCannotLeaveAsAChangeSetAndRecoveryResealsEveryOpenSection()
    {
        const string password = "room-locked-检查-7654321";
        var (basis, a, _) = Pair();
        await WithNotebook(basis, async path =>
        {
            var section = basis.Nodes[1].Id;
            using var local = await NotesSdk.OpenAsync(path);
            var locked = await local.ProtectSectionAsync(section, 1, password);
            using var peer = await NotesSdk.OpenAsync(path);
            var opened = await local.UnlockSectionAsync(section, locked.Revision, password);
            var notes = local.Apply(opened.Revision, SetText(a, "only-inside-the-recovery-copy"));
            Assert.Throws<NotesConflictException>(() => NotesSdk.ExportChanges(opened, notes));
            await peer.UnlockSectionAsync(section, locked.Revision, password);
            peer.Apply(peer.Snapshot.Revision, SetText(a, "only-inside-the-shared-file"));
            await peer.SaveAsync();
            using var changed = await NotesSdk.OpenAsync(path);
            Assert.Throws<NotesConflictException>(() => NotesSdk.ExportChanges(locked, changed.Snapshot));
            await Assert.ThrowsAsync<NotesConflictException>(() => local.ReviewSyncAsync());
            var original = await File.ReadAllBytesAsync(path);
            string copy = Path.Combine(Path.GetDirectoryName(path)!, "备份.jnotes");
            await local.SaveRecoveryCopyAsync(copy);
            Assert.DoesNotContain("only-inside-the-recovery-copy", await File.ReadAllTextAsync(copy));
            await Assert.ThrowsAsync<NotesConflictException>(() => local.SaveRecoveryCopyAsync(copy));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Same(notes, local.Snapshot);
            Assert.True(local.HasPendingChanges);
            using var recovered = await NotesSdk.OpenAsync(copy);
            Assert.Empty(recovered.Snapshot.Objects);
            Assert.Single(recovered.Snapshot.LockedSections);
            var unlocked = await recovered.UnlockSectionAsync(section, recovered.Snapshot.Revision, password);
            Assert.Equal("only-inside-the-recovery-copy", Value(unlocked, a.Id));
        });
    }

    [Fact]
    public async Task ReloadRequiresAnIntactBackupOfThisExactSessionAndKeepsBothCopies()
    {
        var (basis, a, _) = Pair();
        await WithNotebook(basis, async path =>
        {
            using var local = await NotesSdk.OpenAsync(path);
            using var peer = await NotesSdk.OpenAsync(path);
            peer.Apply(1, SetText(a, "原文件"));
            await peer.SaveAsync();
            local.Apply(1, SetText(a, "单独保留"));
            var copy = await local.SaveRecoveryCopyAsync(Path.Combine(Path.GetDirectoryName(path)!, "独立副本.jnotes"));
            Assert.Equal(2, copy.Revision);
            await Assert.ThrowsAsync<NotesConflictException>(() => peer.ReopenAfterRecoveryAsync(copy));
            using var original = await local.ReopenAfterRecoveryAsync(copy);
            Assert.Equal("原文件", Value(original.Snapshot, a.Id));
            Assert.Equal("单独保留", Value(local.Snapshot, a.Id));
            Assert.False(original.HasPendingChanges);
            Assert.True(local.HasPendingChanges);
            var bytes = await File.ReadAllBytesAsync(copy.Path);
            await File.AppendAllTextAsync(copy.Path, " ");
            await Assert.ThrowsAsync<NotesConflictException>(() => local.ReopenAfterRecoveryAsync(copy));
            await File.WriteAllBytesAsync(copy.Path, bytes);
            local.Apply(2, SetText(a, "后续编辑"));
            await Assert.ThrowsAsync<NotesConflictException>(() => local.ReopenAfterRecoveryAsync(copy));
            Assert.Equal("后续编辑", Value(local.Snapshot, a.Id));
        });
    }

    private static (NotesSnapshot, NotesObject, NotesObject) Pair()
    {
        using var session = NotesSdk.Create();
        var page = session.Snapshot.Nodes.Last().Id;
        var a = new NotesObject(Guid.NewGuid(), page, new(42, 40, 480, 130), NotesText.FromText("说明"));
        var b = new NotesObject(Guid.NewGuid(), page, new(42, 208, 480, 130), NotesText.FromText("日程"));
        return (session.Apply(0, new SetNotesObject(a), new SetNotesObject(b)), a, b);
    }

    private static SetNotesObject SetText(NotesObject item, string value) =>
        new(item with { Content = NotesText.FromText(value) });

    private static string Value(NotesSnapshot snapshot, Guid objectId) =>
        ((NotesText)snapshot.Objects.Single(o => o.Id == objectId).Content).Blocks.Single().Text;

    private static async Task WithNotebook(NotesSnapshot basis, Func<string, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("works-notes-sync-");
        try
        {
            var path = Path.Combine(directory.FullName, "本地.jnotes");
            await NotesSdk.SaveCopyAsync(basis, path);
            await test(path);
            Assert.Empty(directory.EnumerateFiles("*.tmp"));
            Assert.Empty(directory.EnumerateFiles("*.lock"));
        }
        finally { directory.Delete(recursive: true); }
    }
}
