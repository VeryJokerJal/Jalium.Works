using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SharedDraftProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, string folder)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var space = new WorksFileSpaceClient(ownerHttp);
        using var transport = new InterruptedTransport();
        using var network = new HttpClient(transport, disposeHandler: false) { BaseAddress = origin };
        network.DefaultRequestHeaders.Authorization = memberHttp.DefaultRequestHeaders.Authorization;
        var folders = new WorksSharedFolderClient(network);
        var recipient = new WorksSharedDocumentClient(network);
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var file = await ImportAsync("Offline planning.txt");
        var root = (await ChangeAsync(new CreateRemoteFileFolder(null, null, "Offline proof folder"))).AffectedId;
        await ChangeAsync(new MoveRemoteFile(file.Id, null, root));
        var link = await space.CreateFolderLinkAsync(root, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
        var address = WorksSharedFolderClient.GetLinkAddress(origin, link);
        var opened = await OpenFolderFileAsync();
        var alternateActor = await (await new WorksSharedFolderClient(ownerHttp).OpenAsync(address)).OpenFileAsync(file.Id);
        var direct = await owner.CreateLinkAsync(file.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
        var directGrant = await recipient.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, direct));

        string location = Path.Combine(folder, "synchronization.shared");
        var working = await ReadAsync(opened);
        using (var draft = WorksSharedDraft.Create(location, opened))
        {
            Replace(working, "Prepared while offline.");
            transport.Down = true;
            await FailsAsync<HttpRequestException>(() => draft.SubmitAsync(opened, working));
            Require(draft.HasPendingSubmission && draft.StoredWorkingRevision == working.Snapshot.Revision &&
                File.Exists(location), "An interrupted attempt failed to save a replayable local draft.");
        }
        Require((await owner.GetAsync(file.Id)).CurrentVersion.Revision == 0, "The service claimed a disconnected submission.");
        CheckDraftMetadata(location, link.Key, network.DefaultRequestHeaders.Authorization!.Parameter!);

        transport.Down = false;
        var restored = await WorksSharedDraft.OpenAsync(location);
        using (var draft = restored.Draft)
        {
            Require(Text(restored.Session) == "Prepared while offline." && draft.BaseRevision == 0,
                "Reopening a draft lost its working text or baseline.");
            await FailsAsync<IOException>(async () => { using var duplicate = (await WorksSharedDraft.OpenAsync(location)).Draft; });
            Require(!draft.Matches(alternateActor) && !draft.Matches(directGrant), "An unrelated share or actor could resume a draft.");
            await FailsAsync<InvalidOperationException>(() => draft.SubmitAsync(alternateActor, restored.Session));
            await FailsAsync<InvalidOperationException>(() => draft.SubmitAsync(directGrant, restored.Session));
            Replace(restored.Session, "A later local change.");
            await draft.CheckpointAsync(restored.Session);
            transport.DropReceipt = true;
            await FailsAsync<HttpRequestException>(async () => await draft.SubmitAsync(await OpenFolderFileAsync(), restored.Session));
            Require(draft.HasPendingSubmission && (await owner.GetAsync(file.Id)).CurrentVersion.Revision == 1,
                "The service did not persist the single revision whose response was lost.");
            Require(Text(await ReadAsync(opened)) == "Prepared while offline.",
                "The retry changed the bytes of the original submission.");
        }

        var recovered = await WorksSharedDraft.OpenAsync(location);
        using (var draft = recovered.Draft)
        {
            var fresh = await OpenFolderFileAsync();
            Require(draft.Matches(fresh) && Text(recovered.Session) == "A later local change.",
                "A fresh grant was not matched to its original draft or the later edit was lost.");
            Require((await draft.SubmitAsync(fresh, recovered.Session))?.Revision == 1 &&
                recovered.Session.IsDirty && draft.BaseRevision == 1 && !draft.HasPendingSubmission,
                "The replay failed to advance the baseline while preserving the newer local changes.");
            Require((await owner.GetAsync(file.Id)).CurrentVersion.Revision == 1, "Replaying committed bytes duplicated a revision.");
            Require((await draft.SubmitAsync(fresh, recovered.Session))?.Revision == 2 &&
                !recovered.Session.IsDirty && !File.Exists(location), "The newer draft was not acknowledged and cleaned up.");
        }
        Require(Text(await ReadAsync(opened)) == "A later local change.", "The newer draft did not reach the server.");

        string conflictPath = Path.Combine(folder, "conflict.shared");
        var beforeConflict = await OpenFolderFileAsync();
        var conflictWorking = await ReadAsync(beforeConflict);
        var otherWorking = await ReadAsync(beforeConflict);
        Replace(otherWorking, "A newer cloud revision.");
        using (var scratch = new MemoryStream())
        {
            await DocumentStore.WriteCopyAsync(otherWorking, scratch, DocumentFormat.Works, allowLoss: false);
            scratch.Position = 0;
            await beforeConflict.SubmitEditingSnapshotAsync(scratch, 2, Guid.NewGuid());
        }
        using (var conflict = WorksSharedDraft.Create(conflictPath, beforeConflict))
        {
            Replace(conflictWorking, "Retain this conflicting edit.");
            await Denied("REVISION_CONFLICT", () => conflict.SubmitAsync(beforeConflict, conflictWorking));
            Require(conflict.HasConflict && conflictWorking.IsDirty, "A revision conflict was shown as saved.");
        }
        var reopenedConflict = await WorksSharedDraft.OpenAsync(conflictPath);
        using (reopenedConflict.Draft)
        {
            Require(reopenedConflict.Draft.HasConflict && Text(reopenedConflict.Session) == "Retain this conflicting edit.",
                "A conflict failed to retain the editable local copy after reopening.");
        }

        var warm = await OpenFolderFileAsync();
        var diskWorking = await ReadAsync(warm);
        Replace(diskWorking, "Disk write failure proof.");
        string unwritable = Path.Combine(folder, "blocked-destination.shared");
        using (var blocked = WorksSharedDraft.Create(unwritable, warm))
        {
            Directory.CreateDirectory(unwritable);
            int writes = transport.Uploads;
            await FailsFileWriteAsync(() => blocked.SubmitAsync(warm, diskWorking));
            Require(blocked.StoredWorkingRevision is null && transport.Uploads == writes && diskWorking.IsDirty,
                "A failed disk write was acknowledged or uploaded.");
        }

        string revokedPath = Path.Combine(folder, "revoked.shared");
        using (var revoked = WorksSharedDraft.Create(revokedPath, warm))
        {
            var local = await ReadAsync(warm);
            Replace(local, "Retained after access was revoked.");
            transport.Down = true;
            await FailsAsync<HttpRequestException>(() => revoked.SubmitAsync(warm, local));
            transport.Down = false;
            await space.RevokeFolderLinkAsync(root, link.Link.Id);
            int writes = transport.Uploads;
            await Denied("SHARE_UNAVAILABLE", () => revoked.SubmitAsync(warm, local));
            Require(revoked.HasPendingSubmission && local.IsDirty && transport.Uploads == writes &&
                (await owner.GetAsync(file.Id)).CurrentVersion.Revision == 3, "Revoked access started an upload, advanced the revision, or lost a draft.");
        }
        var sheet = Worksheet.Create("Offline budget");
        var cell = new CellAddress(0, 0);
        await VerifyDocumentAsync(new WorkbookDocument(Guid.NewGuid(), [sheet]), "Spreadsheet draft",
            new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(cell, new("=2+3"))),
            document => document is WorkbookDocument book && book.Sheets[0].Cells[cell].Input == "=2+3");
        var first = new Slide(Guid.NewGuid(), null, []);
        var copyId = Guid.NewGuid();
        await VerifyDocumentAsync(new PresentationDocument(Guid.NewGuid(), [first]), "Presentation draft",
            new DuplicatePresentationSlide(first.Id, copyId),
            document => document is PresentationDocument deck && deck.Slides is [_, { Id: var id }] && id == copyId);
        Console.WriteLine("Verified Word, Excel and PowerPoint draft recovery, scoped reconnection, exact replay, newer edits, conflicts, disk failure and revocation.");

        async Task<RemoteDocument> ImportAsync(string name)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Planning fixture."));
            return await owner.ImportAsync(stream, name, Guid.NewGuid());
        }

        async Task<RemoteFileSpaceResult> ChangeAsync(RemoteFileSpaceChange change) =>
            await space.ApplyAsync(new((await space.GetAsync()).Revision, change));

        async Task<WorksSharedDocumentSession> OpenFolderFileAsync() => await (await folders.OpenAsync(address)).OpenFileAsync(file.Id);

        async Task VerifyDocumentAsync(OfficeDocument model, string name, DocumentEdit edit, Func<OfficeDocument, bool> expected)
        {
            using var seed = new MemoryStream();
            await DocumentStore.WriteCopyAsync(DocumentSession.FromDocument(model), seed, DocumentFormat.Works, allowLoss: false);
            seed.Position = 0;
            var created = await owner.ImportAsync(seed, name + ".jwork", Guid.NewGuid());
            var access = await owner.CreateLinkAsync(created.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
            var fileAddress = WorksSharedDocumentClient.GetLinkAddress(origin, access);
            var initial = await recipient.OpenAsync(fileAddress);
            string path = Path.Combine(folder, name + ".shared");
            using (var draft = WorksSharedDraft.Create(path, initial))
            {
                var working = await ReadAsync(initial);
                working.Execute(EditCommand.Create(working.Snapshot, edit));
                await draft.CheckpointAsync(working);
            }
            var (resumed, restored) = await WorksSharedDraft.OpenAsync(path);
            using (resumed)
            {
                Require(expected(restored.Snapshot.Document), "An offline document changed when reopened.");
                Require((await resumed.SubmitAsync(initial, restored))?.Revision == 1 &&
                    !restored.IsDirty, "An offline document was not submitted.");
            }
            var committed = await ReadAsync(initial);
            Require(expected(committed.Snapshot.Document), "The offline edit was missing from the server.");
        }
    }

    private static async Task<DocumentSession> ReadAsync(WorksSharedDocumentSession session)
    {
        using var stream = new MemoryStream();
        await session.DownloadEditingSnapshotAsync((await session.GetAsync()).Version.Revision, stream);
        stream.Position = 0;
        return await DocumentStore.OpenAsync(stream, "editing.jwork");
    }

    private static TextParagraph Paragraph(DocumentSession session) => ((TextDocument)session.Snapshot.Document).Paragraphs[0];
    private static string Text(DocumentSession session) => Paragraph(session).Text;

    private static void Replace(DocumentSession session, string text)
    {
        var paragraph = Paragraph(session);
        var edit = new ReplaceTextRanges([new(paragraph.Id, 0, paragraph.Text, text)], "Draft fixture", DateTimeOffset.UtcNow);
        session.Execute(EditCommand.Create(session.Snapshot, edit, "Draft fixture"));
    }

    private static async Task FailsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected a test failure of type {typeof(T).Name}.");
    }

    private static async Task FailsFileWriteAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("The occupied storage path did not fail.");
    }

    private static void CheckDraftMetadata(string location, params string[] secrets)
    {
        using var zip = ZipFile.OpenRead(location);
        using var input = zip.GetEntry("draft.json")!.Open();
        using var reader = new StreamReader(input);
        var metadata = reader.ReadToEnd();
        Require(!secrets.Any(secret => metadata.Contains(secret, StringComparison.Ordinal)) &&
            !metadata.Contains("ticket", StringComparison.OrdinalIgnoreCase), "A credential was written into local draft metadata.");
    }

    private sealed class InterruptedTransport() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        internal bool Down { get; set; }
        internal bool DropReceipt { get; set; }
        internal int Uploads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down) throw new HttpRequestException("Fixture network unavailable.");
            bool upload = request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/editing");
            if (upload) Uploads++;
            var response = await base.SendAsync(request, cancellationToken);
            if (!upload || !DropReceipt || !response.IsSuccessStatusCode) return response;
            DropReceipt = false;
            response.Dispose();
            throw new HttpRequestException("Fixture upload accepted; reply unavailable.");
        }
    }
}
