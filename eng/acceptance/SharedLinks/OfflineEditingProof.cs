using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class OfflineEditingProof
{
    private const string Manifest = "offline-edit-pins.txt";
    private const string Before = "Original offline document.";
    private const string Local = "Edited entirely offline.";
    private const string NewerLocal = "Later offline edits retained after a lost reply.";

    internal static async Task PinAsync(HttpClient ownerHttp, HttpClient memberHttp, string folder)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var memberSpace = new WorksFileSpaceClient(memberHttp);
        var memberId = (await memberSpace.GetAsync()).SubjectId;
        var ownerSpace = new WorksFileSpaceClient(ownerHttp);
        var cache = OwnerCache(folder);

        var ids = new List<Guid>();
        foreach (string name in new[] { "Local editing.txt", "Conflicting editing.txt", "Deleted while offline.txt" })
            ids.Add((await cache.PinAsync(ownerSpace, (await ImportText(owner, name)).Id)).Id);

        var worksheet = Worksheet.Create("Budget");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [worksheet]);
        ids.Add((await cache.PinAsync(ownerSpace, await ImportModel(owner, workbook, "Offline budget.jwork"))).Id);
        var slide = DocumentFactory.CreateSlide();
        var presentation = new PresentationDocument(Guid.NewGuid(), [slide]);
        ids.Add((await cache.PinAsync(ownerSpace, await ImportModel(owner, presentation, "Offline slides.jwork"))).Id);

        var granted = await ImportText(owner, "Access withdrawn.txt");
        await owner.ShareAsync(granted.Id, new(memberId, RemoteDocumentRole.Editor));
        ids.Add((await MemberCache(folder).PinAsync(memberSpace, granted.Id)).Id);
        await File.WriteAllLinesAsync(Path.Combine(folder, Manifest), ids.Select(id => id.ToString("D")));
        Require((await cache.InspectAsync()).Files.All(WorksOfflineFileCache.CanStartEdit), "The permitted pins did not retain their editing role.");
    }

    internal static async Task ChangeOfflineAsync(string folder)
    {
        var ids = await ReadIds(folder);
        var cache = OwnerCache(folder);
        foreach (Guid id in ids.Take(3))
        {
            await SaveTextAsync(cache, id, Local);
            var pinned = await cache.OpenReadAsync(id);
            await using (var content = pinned.Content)
            {
                using var reader = new StreamReader(content);
                Require(await reader.ReadToEndAsync() == Before, "Editing changed a previously verified pin.");
            }
        }

        var book = await cache.OpenEditingAsync(ids[3]);
        var workbook = (WorkbookDocument)book.Document.Snapshot.Document;
        book.Document.Execute(EditCommand.Create(book.Document.Snapshot, new SetCells(workbook.Sheets[0].Id,
            ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new Cell("=24+18")))));
        await cache.SaveEditingAsync(book);

        var deck = await cache.OpenEditingAsync(ids[4]);
        var presentation = (PresentationDocument)deck.Document.Snapshot.Document;
        deck.Document.Execute(EditCommand.Create(deck.Document.Snapshot, new SetSlides(presentation.Slides.Add(DocumentFactory.CreateSlide()))));
        await cache.SaveEditingAsync(deck);

        await SaveTextAsync(MemberCache(folder), ids[5], Local);
        await Denied("OFFLINE_EDIT_PENDING", () => cache.RemoveAsync(ids[0]));
        var restart = OwnerCache(folder);
        var reopened = await restart.OpenEditingAsync(ids[0]);
        Require(ReadText(reopened.Document) == Local && !reopened.Document.IsDirty, "The verified offline edit did not reopen after reinitializing the cache.");
        Console.WriteLine("Saved Word, Excel and PowerPoint edits with the service stopped, then reopened the durable local snapshots.");
    }

    internal static async Task SynchronizeAsync(HttpClient ownerHttp, HttpClient memberHttp, string folder)
    {
        var ids = await ReadIds(folder);
        var owner = new WorksDocumentClient(ownerHttp);
        var ownerSpace = new WorksFileSpaceClient(ownerHttp);
        var member = new WorksDocumentClient(memberHttp);
        var memberSpace = new WorksFileSpaceClient(memberHttp);
        var cache = OwnerCache(folder);
        var items = (await cache.InspectAsync()).Files.ToDictionary(file => file.Id);
        Guid clean = items[ids[0]].DocumentId, conflict = items[ids[1]].DocumentId, trash = items[ids[2]].DocumentId;
        Guid book = items[ids[3]].DocumentId, deck = items[ids[4]].DocumentId;
        var revoked = (await MemberCache(folder).InspectAsync()).Files.Single();

        using (var head = new MemoryStream())
        {
            await owner.DownloadAsync(conflict, head);
            head.Position = 0;
            var original = await DocumentStore.OpenAsync(head, items[ids[1]].Version!.Name);
            var paragraph = ((TextDocument)original.Snapshot.Document).Paragraphs[0];
            await owner.ApplyCommandsAsync(conflict, new(0, Guid.NewGuid(), [Replace(paragraph, "Authoritative remote change.")]));
        }

        var snapshot = await ownerSpace.GetAsync();
        await ownerSpace.ApplyAsync(new(snapshot.Revision, new SetRemoteFileTrash(trash, true)));

        string draftPath = Directory.EnumerateFiles(Path.Combine(folder, "offline-edit-member", revoked.Id.ToString("N")), "*.jwork").Single();
        var memberAccount = await memberSpace.GetAsync();
        var source = await WorksDocumentClient.InspectUploadFileAsync(draftPath);
        var permissionRace = new RemoteBeginDocumentUpload(Guid.NewGuid(), source, new(memberAccount.TenantId, memberAccount.SubjectId))
        {
            RevisionTarget = new(revoked.DocumentId, revoked.Version!.Revision, revoked.Version.Sha256)
        };
        var stage = await member.BeginUploadAsync(permissionRace);
        byte[] chunk = [1, 2, 3];
        await owner.RevokeAsync(revoked.DocumentId, memberAccount.SubjectId);
        await Denied("DOCUMENT_NOT_FOUND", () => member.UploadChunkAsync(stage.Id, 0, chunk));
        await Denied("DOCUMENT_NOT_FOUND", () => member.CompleteRevisionUploadAsync(stage.Id, permissionRace));
        await member.CancelUploadAsync(new RemoteCancelDocumentUpload(permissionRace.Key, permissionRace.Account)
        { TargetDocumentId = revoked.DocumentId });

        using var wire = new EditWire { LoseNextReceipt = true };
        using var unreliable = WithWire(ownerHttp, wire);
        try
        {
            await cache.SynchronizeAsync(new WorksFileSpaceClient(unreliable));
            throw new InvalidOperationException("Expected the offline commit receipt to be lost.");
        }
        catch (HttpRequestException error) when (error.Message == EditWire.LostReceipt) { }
        Require((await owner.GetAsync(clean)).CurrentVersion.Revision == 1, "The simulated interruption occurred before finalization.");
        await SaveTextAsync(OwnerCache(folder), ids[0], NewerLocal);

        var restarted = OwnerCache(folder);
        var result = await restarted.SynchronizeAsync(ownerSpace);
        Require(result.Uploaded == 4 && result.ConflictCopies == 1 && result.PendingEdits == 1 && result.Unavailable == 1,
            $"Wrong synchronization result: {result.Uploaded} uploads, {result.ConflictCopies} branches, {result.PendingEdits} pending, {result.Unavailable} unavailable.");
        Require((await owner.GetAsync(clean)).CurrentVersion.Revision == 2 && await GetRemoteText(owner, clean) == NewerLocal,
            "Replaying an acknowledged submission lost or duplicated a newer saved generation.");
        Require(await GetRemoteText(owner, conflict) == "Authoritative remote change.", "The original revision was overwritten after a conflict.");

        var after = (await OwnerCache(folder).InspectAsync()).Files.ToDictionary(file => file.Id);
        Require(after[ids[1]].Editing is { IsConflictCopy: true, HasPendingChanges: false } branch && branch.TargetDocumentId != conflict,
            "The conflict branch was not stored in the offline catalog.");
        var branchId = after[ids[1]].Editing!.TargetDocumentId;
        var copy = await owner.GetAsync(branchId);
        Require(copy.CurrentVersion.ConflictOf == conflict && copy.CurrentVersion.ConflictBaseRevision == 0 &&
            await GetRemoteText(owner, branchId) == Local, "The conflict did not preserve its origin and the local work.");
        Require(after[ids[2]].Editing is { HasPendingChanges: true, WriteAccessUnavailable: true } &&
            ReadText((await restarted.OpenEditingAsync(ids[2])).Document) == Local,
            "Trashing an original removed its offline edits.");
        await SaveTextAsync(restarted, ids[1], "Continued editing on the branch.");
        Require((await restarted.SynchronizeAsync(ownerSpace)).Uploaded == 1 && await GetRemoteText(owner, branchId) == "Continued editing on the branch.",
            "A later branch edit did not reuse its conflict document.");
        Require((await ownerSpace.GetAsync()).Files.Count(file => file.DocumentId == branchId) == 1, "Retry created a duplicate conflict copy.");

        using var memberWire = new EditWire();
        using var observed = WithWire(memberHttp, memberWire);
        var localMember = MemberCache(folder);
        var denied = await localMember.SynchronizeAsync(new WorksFileSpaceClient(observed));
        Require(denied.PendingEdits == 1 && denied.Uploaded == 0 && memberWire.UploadRequests == 0 &&
            ReadText((await localMember.OpenEditingAsync(ids[5])).Document) == Local,
            "Revocation uploaded protected bytes or removed previously saved local work.");
        Require(await GetRemoteText(owner, revoked.DocumentId) == Before, "The revoked work changed the server archive.");

        var savedBook = (WorkbookDocument)(await GetRemoteDocument(owner, book)).Snapshot.Document;
        var savedDeck = (PresentationDocument)(await GetRemoteDocument(owner, deck)).Snapshot.Document;
        Require(savedBook.Sheets[0].Cells.GetValueOrDefault(new CellAddress(1, 1))?.Input == "=24+18" && savedDeck.Slides.Length == 2,
            "The offline workbook or presentation did not preserve its edited semantics.");
        Console.WriteLine("Verified reconnect authorization, original and branch content, deleted originals, saved edits after a lost commit receipt, and three editable document kinds.");
    }

    private static async Task SaveTextAsync(WorksOfflineFileCache cache, Guid id, string value)
    {
        var editing = await cache.OpenEditingAsync(id);
        var snapshot = editing.Document.Snapshot;
        var paragraph = ((TextDocument)snapshot.Document).Paragraphs[0];
        editing.Document.Execute(EditCommand.Create(snapshot, Replace(paragraph, value)));
        Require((await cache.SaveEditingAsync(editing)).HasPendingChanges && !editing.Document.IsDirty, "Local storage did not acknowledge the edited snapshot.");
    }

    private static ReplaceTextRanges Replace(TextParagraph paragraph, string value) =>
        new([new(paragraph.Id, 0, paragraph.Text, value)], "Offline proof", DateTimeOffset.UtcNow);

    private static async Task<RemoteDocument> ImportText(WorksDocumentClient owner, string name)
    {
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(Before));
        return await owner.ImportAsync(bytes, name, Guid.NewGuid());
    }

    private static async Task<Guid> ImportModel(WorksDocumentClient owner, OfficeDocument document, string name)
    {
        await using var fixture = WorksSdk.FromDocument(document);
        using var data = new MemoryStream();
        await fixture.SaveCopyAsync(data, DocumentFormat.Works);
        data.Position = 0;
        return (await owner.ImportAsync(data, name, Guid.NewGuid())).Id;
    }

    private static async Task<DocumentSession> GetRemoteDocument(WorksDocumentClient owner, Guid id)
    {
        var document = await owner.GetAsync(id);
        using var content = new MemoryStream();
        await owner.DownloadAsync(id, content);
        content.Position = 0;
        return await DocumentStore.OpenAsync(content, document.CurrentVersion.Name, readOnly: true);
    }

    private static async Task<string> GetRemoteText(WorksDocumentClient owner, Guid id) => ReadText(await GetRemoteDocument(owner, id));

    private static string ReadText(DocumentSession document) => ((TextDocument)document.Snapshot.Document).Paragraphs[0].Text;

    private static WorksOfflineFileCache OwnerCache(string folder) => new(Path.Combine(folder, "offline-edit-owner"));
    private static WorksOfflineFileCache MemberCache(string folder) => new(Path.Combine(folder, "offline-edit-member"));

    private static async Task<Guid[]> ReadIds(string folder) =>
        (await File.ReadAllLinesAsync(Path.Combine(folder, Manifest))).Select(Guid.Parse).ToArray();

    private static HttpClient WithWire(HttpClient template, EditWire wire)
    {
        var client = new HttpClient(wire, disposeHandler: false) { BaseAddress = template.BaseAddress };
        client.DefaultRequestHeaders.Authorization = template.DefaultRequestHeaders.Authorization;
        return client;
    }

    private sealed class EditWire() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        internal const string LostReceipt = "Simulated loss of the offline revision receipt.";
        internal bool LoseNextReceipt { get; set; }
        internal int UploadRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/v1/documents/uploads", StringComparison.Ordinal)) UploadRequests++;
            var response = await base.SendAsync(request, token);
            if (!LoseNextReceipt || !response.IsSuccessStatusCode || !path.EndsWith("/complete-revision", StringComparison.Ordinal))
                return response;
            LoseNextReceipt = false;
            response.Dispose();
            throw new HttpRequestException(LostReceipt);
        }
    }
}
