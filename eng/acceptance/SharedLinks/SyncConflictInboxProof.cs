using System.Security.Cryptography;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SyncConflictInboxProof
{
    private const string Checkpoint = "sync-conflict-notices.txt";

    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, HttpClient linkOnlyHttp,
        HttpClient foreignHttp, HttpClient anonymousHttp, string folder)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var member = new WorksDocumentClient(memberHttp);
        var memberInbox = new WorksInboxClient(memberHttp);
        var ownerInbox = new WorksInboxClient(ownerHttp);
        var memberAccount = (await new WorksFileSpaceClient(memberHttp).GetAsync()).SubjectId;
        var initialPreferences = await memberInbox.GetAsync();
        Require(initialPreferences.Preferences.SyncConflicts, "An existing inbox profile did not default to receiving conflict notices.");

        var model = new TextDocument(Guid.NewGuid(), [
            TextParagraph.Create("initial"),
            TextParagraph.Create("offline paragraph"),
            TextParagraph.Create("merge paragraph")
        ], new PageSetup());
        using var original = new MemoryStream(await EncodeAsync(model));
        var document = await owner.ImportAsync(original, "Conflict notice source.jwork", Guid.NewGuid());
        var baseline = document.CurrentVersion;
        await owner.ShareAsync(document.Id, new(memberAccount, RemoteDocumentRole.Editor));

        var cleanBytes = await EncodeAsync(Replace(model, 1, "synchronized edit"));
        var clean = await UploadAsync(member, document.Id, baseline, cleanBytes);
        Require(!clean.Receipt.IsConflictCopy && clean.Receipt.DocumentId == document.Id && clean.Receipt.Version.Revision == 1 &&
            (await NoticesAsync(memberInbox, document.Id)).Length == 0,
            "A successful, non-conflicting offline synchronization produced a conflict notice.");
        var head = await owner.ApplyCommandsAsync(document.Id, new(clean.Receipt.Version.Revision, Guid.NewGuid(),
            [new ReplaceTextRanges([new(model.Paragraphs[0].Id, 0, "initial", "remote outcome")], "Owner", DateTimeOffset.UtcNow)]));
        var conflictingBytes = await EncodeAsync(Replace(model, 0, "unsynchronized local outcome"));
        var offline = await UploadAsync(member, document.Id, baseline, conflictingBytes);
        var repeatedUpload = await member.CompleteRevisionUploadAsync(offline.Id, offline.Request);
        Require(offline.Receipt.IsConflictCopy && repeatedUpload.DocumentId == offline.Receipt.DocumentId &&
            repeatedUpload.Version.Sha256 == offline.Receipt.Version.Sha256 &&
            offline.Receipt.Version is { Revision: 0, ConflictOf: var originalId, ConflictBaseRevision: 0 } &&
            originalId == document.Id, "Offline conflict or its retry did not retain the exact editable copy.");
        Guid branchId = offline.Receipt.DocumentId;
        var offlineNotice = (await NoticesAsync(memberInbox, branchId)).Single();
        Require(offlineNotice is { Revision: 0, IsRead: false, Conflict.Kind: RemoteSyncConflictKind.OfflineCopy } &&
            offlineNotice.Conflict == new RemoteSyncConflict(RemoteSyncConflictKind.OfflineCopy, baseline.Revision, head.Revision),
            "The conflict copy notice failed to identify the branch, baseline and competing revision.");

        using var branch = new MemoryStream();
        await member.DownloadAsync(branchId, branch, offlineNotice.Revision);
        Require(Digest(branch.ToArray()) == Digest(conflictingBytes) &&
            (await owner.GetAsync(document.Id)).CurrentVersion.Sha256 == head.Sha256,
            "The conflict notice did not open the verified local edits, or overwrote the original.");
        await Denied("DOCUMENT_NOT_FOUND", () => owner.DownloadAsync(branchId, Stream.Null, 0));
        await Denied("DOCUMENT_NOT_FOUND", () => new WorksDocumentClient(foreignHttp).DownloadAsync(branchId, Stream.Null, 0));

        var grant = await owner.CreateLinkAsync(document.Id,
            new(RemoteLinkAudience.Anyone, RemoteLinkAccess.Edit, DateTimeOffset.UtcNow.AddHours(1)));
        var address = WorksSharedDocumentClient.GetLinkAddress(origin, grant);
        var memberShared = new WorksSharedDocumentClient(memberHttp);
        var edit = await memberShared.OpenAsync(address);
        Guid operation = Guid.NewGuid();
        await Denied("REVISION_CONFLICT", () => MergeAsync(edit, conflictingBytes, baseline.Revision, operation));
        await Denied("REVISION_CONFLICT", () => MergeAsync(edit, conflictingBytes, baseline.Revision, operation));
        var sharedNotice = (await NoticesAsync(memberInbox, document.Id)).Single();
        Require(sharedNotice is { IsRead: false, Conflict.Kind: RemoteSyncConflictKind.SharedMerge } &&
            sharedNotice.Revision == head.Revision &&
            sharedNotice.Conflict == new RemoteSyncConflict(RemoteSyncConflictKind.SharedMerge, baseline.Revision, head.Revision),
            "A repeated semantic conflict did not deliver exactly one notice for the competing revision.");

        foreach (var client in new[] { linkOnlyHttp, foreignHttp, anonymousHttp })
        {
            var limited = await new WorksSharedDocumentClient(client).OpenAsync(address);
            await Denied("REVISION_CONFLICT", () => MergeAsync(limited, conflictingBytes, baseline.Revision, Guid.NewGuid()));
        }

        Require((await NoticesAsync(memberInbox, document.Id)).Length == 1 &&
            (await NoticesAsync(ownerInbox, document.Id, branchId)).Length == 0 &&
            (await NoticesAsync(new WorksInboxClient(linkOnlyHttp), document.Id, branchId)).Length == 0 &&
            (await NoticesAsync(new WorksInboxClient(foreignHttp), document.Id, branchId)).Length == 0,
            "A shared or offline conflict notice reached anyone besides the directly authorized submitting account.");
        await Denied("AUTH_REQUIRED", () => new WorksInboxClient(anonymousHttp).GetAsync());

        var independentBytes = await EncodeAsync(Replace(model, 2, "merged edit"));
        var merged = await MergeAsync(edit, independentBytes, baseline.Revision, Guid.NewGuid());
        Require(merged.RebasedFromRevision == baseline.Revision && merged.Revision == head.Revision + 1,
            "The expected non-conflicting shared merge did not commit.");
        await Denied("REVISION_CONFLICT", () => MergeAsync(edit, conflictingBytes, merged.Revision, Guid.NewGuid()));
        await Denied("REVISION_CONFLICT", () => MergeAsync(edit, conflictingBytes, baseline.Revision, operation));
        var preserved = (await NoticesAsync(memberInbox, document.Id)).Single();
        Require(preserved.Id == sharedNotice.Id && preserved.Revision == head.Revision,
            "A successful merge, invalid merge baseline, or conflict replay added or retargeted a notice.");
        using var comparison = new MemoryStream();
        await member.DownloadAsync(document.Id, comparison, preserved.Revision);
        Require(Digest(comparison.ToArray()) == head.Sha256,
            "The competing version could not be opened exactly after later changes to the document.");

        var preferences = await memberInbox.GetAsync();
        var muted = await memberInbox.SetPreferencesAsync(new(preferences.PreferencesVersion,
            preferences.Preferences with { SyncConflicts = false }));
        Guid mutedOperation = Guid.NewGuid();
        await Denied("REVISION_CONFLICT", () => MergeAsync(edit, conflictingBytes, baseline.Revision, mutedOperation));
        var mutedCopy = await UploadAsync(member, document.Id, baseline, conflictingBytes);
        Require(mutedCopy.Receipt.IsConflictCopy && mutedCopy.Receipt.DocumentId != branchId &&
            (await NoticesAsync(memberInbox, document.Id, branchId, mutedCopy.Receipt.DocumentId)).Length == 2,
            "Disabling notifications blocked recovery, deleted prior notices, or delivered muted conflicts.");

        await memberInbox.SetPreferencesAsync(new(muted.PreferencesVersion, muted.Preferences with { SyncConflicts = true }));
        await Denied("REVISION_CONFLICT", () => MergeAsync(edit, conflictingBytes, baseline.Revision, mutedOperation));
        Require((await member.BeginUploadAsync(mutedCopy.Request)).PublishedRevision?.DocumentId == mutedCopy.Receipt.DocumentId &&
            (await NoticesAsync(memberInbox, document.Id, branchId, mutedCopy.Receipt.DocumentId)).Length == 2,
            "A previously muted conflict was delivered when the original operation was retried after opting back in.");

        await owner.RevokeAsync(document.Id, memberAccount);
        Require((await NoticesAsync(memberInbox, document.Id)).Length == 0 &&
            (await NoticesAsync(memberInbox, branchId)).Length == 1,
            "Revocation leaked an original revision or removed the uploader's independent copy.");
        await Denied("DOCUMENT_NOT_FOUND", () => member.DownloadAsync(document.Id, Stream.Null, head.Revision));
        await owner.ShareAsync(document.Id, new(memberAccount, RemoteDocumentRole.Editor));
        var renewed = await memberShared.OpenAsync(address);
        await Denied("REVISION_CONFLICT", () => MergeAsync(renewed, conflictingBytes, baseline.Revision, operation));
        Require((await NoticesAsync(memberInbox, document.Id)).Length == 0,
            "Retry after a fresh direct grant resurrected a removed conflict notice.");
        await Denied("REVISION_CONFLICT", () => MergeAsync(renewed, conflictingBytes, baseline.Revision, Guid.NewGuid()));
        var recent = (await NoticesAsync(memberInbox, document.Id)).Single();
        Require(recent.Id != sharedNotice.Id && recent.Revision == merged.Revision,
            "A new conflict did not record the later competing revision independently.");

        await memberInbox.MarkReadAsync(new(Ids: [offlineNotice.Id, recent.Id]));
        preferences = await memberInbox.GetAsync();
        await memberInbox.SetPreferencesAsync(new(preferences.PreferencesVersion, preferences.Preferences with { SyncConflicts = false }));
        await File.WriteAllLinesAsync(Path.Combine(folder, Checkpoint),
            new[] { branchId, offlineNotice.Id, document.Id, recent.Id }.Select(id => id.ToString("D")));
        Console.WriteLine("WORKS_SYNC_CONFLICT_INBOX_OK");
    }

    internal static async Task VerifyRestartAsync(HttpClient memberHttp, string folder)
    {
        var values = (await File.ReadAllLinesAsync(Path.Combine(folder, Checkpoint))).Select(Guid.Parse).ToArray();
        var inbox = new WorksInboxClient(memberHttp);
        var restored = await inbox.GetAsync();
        Require(!restored.Preferences.SyncConflicts &&
            restored.Items.Single(item => item.Id == values[1]) is
                { Revision: 0, IsRead: true, Conflict: { Kind: RemoteSyncConflictKind.OfflineCopy, BaseRevision: 0, ComparedRevision: 2 } } offline &&
            offline.DocumentId == values[0] &&
            restored.Items.Single(item => item.Id == values[3]) is
                { Revision: 3, IsRead: true, Conflict: { Kind: RemoteSyncConflictKind.SharedMerge, BaseRevision: 0, ComparedRevision: 3 } } shared &&
            shared.DocumentId == values[2], "Restart lost conflict metadata, read receipts, or the opt-out.");

        var files = new WorksFileSpaceClient(memberHttp);
        var space = await files.GetAsync();
        await files.ApplyAsync(new(space.Revision, new SetRemoteFileTrash(values[0], true)));
        Require((await NoticesAsync(inbox, values[0])).Length == 0,
            "A conflict branch in the trash remained accessible through the inbox.");
        Console.WriteLine("WORKS_SYNC_CONFLICT_INBOX_RESTART_OK");
    }

    private static async Task<RemoteInboxItem[]> NoticesAsync(WorksInboxClient inbox, params Guid[] documents) =>
        (await inbox.GetAsync()).Items.Where(item =>
            item.Kind == RemoteInboxEventKind.SyncConflict && documents.Contains(item.DocumentId)).ToArray();

    private static TextDocument Replace(TextDocument model, int index, string text) => model with
    {
        Paragraphs = model.Paragraphs.SetItem(index, model.Paragraphs[index] with { Runs = [new TextRun(text)] })
    };

    private static async Task<byte[]> EncodeAsync(TextDocument model)
    {
        await using var document = WorksSdk.FromDocument(model);
        using var bytes = new MemoryStream();
        await document.SaveCopyAsync(bytes, DocumentFormat.Works);
        return bytes.ToArray();
    }

    private static async Task<RemoteDocumentVersion> MergeAsync(WorksSharedDocumentSession session, byte[] bytes, long baseline, Guid key)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return await session.MergeWordEditingSnapshotAsync(stream, baseline, key);
    }

    private static async Task<(Guid Id, RemoteBeginDocumentUpload Request, RemoteRevisionUploadReceipt Receipt)> UploadAsync(
        WorksDocumentClient member, Guid document, RemoteDocumentVersion baseline, byte[] bytes)
    {
        var request = new RemoteBeginDocumentUpload(Guid.NewGuid(), new("Offline draft.jwork", bytes.LongLength, Digest(bytes)))
        {
            RevisionTarget = new(document, baseline.Revision, baseline.Sha256)
        };
        var upload = await member.BeginUploadAsync(request);
        await member.UploadChunkAsync(upload.Id, 0, bytes);
        return (upload.Id, request, await member.CompleteRevisionUploadAsync(upload.Id, request));
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
