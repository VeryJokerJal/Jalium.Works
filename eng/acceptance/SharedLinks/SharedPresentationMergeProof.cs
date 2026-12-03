using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SharedPresentationMergeProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, string directory)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        using var transport = new MergeTransport();
        using var network = new HttpClient(transport, disposeHandler: false) { BaseAddress = origin };
        network.DefaultRequestHeaders.Authorization = memberHttp.DefaultRequestHeaders.Authorization;
        var client = new WorksSharedDocumentClient(network);

        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(90, 70, 370, 66), "Budget");
        var footer = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(70, 420, 280, 52), "Source");
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [title, footer]);
        var basis = new PresentationDocument(Guid.NewGuid(), [slide]);
        await using var fixture = WorksSdk.FromDocument(basis);
        using var data = new MemoryStream();
        await fixture.SaveCopyAsync(data, DocumentFormat.Works);
        data.Position = 0;
        var folder = Path.Combine(directory, "presentation-drafts");
        Directory.CreateDirectory(folder);
        var document = await owner.ImportAsync(data, "Shared brief.jwork", Guid.NewGuid());
        var options = new RemoteLinkOptions(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, DateTimeOffset.UtcNow.AddHours(1));
        var grant = await owner.CreateLinkAsync(document.Id, options);
        var alternate = await owner.CreateLinkAsync(document.Id, options);
        var address = WorksSharedDocumentClient.GetLinkAddress(origin, grant);
        var alternateAddress = WorksSharedDocumentClient.GetLinkAddress(origin, alternate);
        var editor = await client.OpenAsync(address);
        var otherGrant = await client.OpenAsync(alternateAddress);
        Require(editor.Document.SupportsPresentationReconciliation, "The editing link did not advertise presentation reconciliation.");

        var leaseKey = Guid.NewGuid();
        var lease = await editor.AcquirePresentationWriteLeaseAsync(0, leaseKey);
        Require(lease.IdempotencyKey == leaseKey && lease.BaseRevision == 0 && lease.ExpiresAt > DateTimeOffset.UtcNow,
            "The presentation lease did not bind the requested operation.");
        var moveKey = Guid.NewGuid();
        var moved = title with { Bounds = title.Bounds with { X = 155, Y = 105 } };
        await Denied("PRESENTATION_LOCKED", () => owner.AcquirePresentationWriteLeaseAsync(document.Id, 0, moveKey));
        await otherGrant.ReleasePresentationWriteLeaseAsync(leaseKey);
        await Denied("PRESENTATION_LOCKED", () => owner.ApplyCommandsAsync(document.Id,
            new(0, moveKey, [new SetSlides([slide with { Objects = [moved, footer] }])])));
        var wait = lease.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500);
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        await owner.AcquirePresentationWriteLeaseAsync(document.Id, 0, moveKey);

        var path = Path.Combine(folder, "merged.shared");
        var working = await Working(editor, 0);
        using (var draft = WorksSharedDraft.Create(path, editor))
        {
            Change(working, title.Id, item => item with { Text = "Forecast" });
            var layout = await owner.ApplyCommandsAsync(document.Id,
                new(0, moveKey, [new SetSlides([slide with { Objects = [moved, footer] }])]));
            Require(layout.Revision == 1, "The leased operation could not be committed.");
            transport.Drop = true;
            try
            {
                await draft.SubmitAsync(editor, working);
                throw new InvalidOperationException("The presentation merge response was expected to be interrupted.");
            }
            catch (HttpRequestException) when (transport.ReplayedKey != Guid.Empty) { }
            Require(draft.HasPendingSubmission && draft.BaseRevision == 0 && File.Exists(path) &&
                (await owner.GetAsync(document.Id)).CurrentVersion is { Revision: 2, RebasedFromRevision: 0 },
                "The accepted presentation merge did not leave a frozen request and durable receipt.");
            Change(working, footer.Id, item => item with { Text = "Updated sources" });
            await draft.CheckpointAsync(working);
        }

        await UpdateOwner(2, deck => Replace(deck, footer.Id, item => item with { Color = "#552299" }));
        var restored = await WorksSharedDraft.OpenAsync(path);
        using (var recovered = restored.Draft)
        {
            var local = restored.Session;
            Require((await recovered.SubmitAsync(await client.OpenAsync(address), local)) is { Revision: 2, RebasedFromRevision: 0 },
                "An interrupted response did not replay the exact earlier presentation revision.");
            Require(Read(local, title.Id).Bounds == moved.Bounds && Read(local, title.Id).Text == "Forecast" &&
                Read(local, footer.Id).Text == "Updated sources" && local.IsDirty,
                "The title or the later draft edit was not preserved.");
            Require(local.Undo() && Read(local, footer.Id).Text == footer.Text &&
                local.Undo() && Read(local, title.Id).Text == title.Text && Read(local, title.Id).Bounds == moved.Bounds,
                "Presentation merge undo rolled back the other editor's layout.");
            Require(local.Redo() && local.Redo(), "Presentation merge redo was unavailable.");
            Require((await recovered.SubmitAsync(editor, local)) is { Revision: 4, RebasedFromRevision: 2 } &&
                Read(local, footer.Id).Text == "Updated sources" && Read(local, footer.Id).Color == "#552299",
                "The later text and remote property could not be merged.");
        }

        await Denied("MERGE_RECEIPT_NOT_FOUND", () =>
            otherGrant.DownloadPresentationMergeSnapshotAsync(transport.ReplayedKey, Stream.Null));
        var currentEditor = await client.OpenAsync(address);
        Require(currentEditor.Document.Version.Revision == 4, "The conflict test did not open the current presentation.");
        var stale = await Working(currentEditor, 4);
        using (var conflict = WorksSharedDraft.Create(Path.Combine(folder, "delete-conflict.shared"), currentEditor))
        {
            Change(stale, title.Id, item => item with { Text = "Forecast with confirmed details" });
            await UpdateOwner(4, deck => deck with
            {
                Slides = [deck.Slides[0] with { Objects = deck.Slides[0].Objects.RemoveAll(item => item.Id == title.Id) }]
            });
            await Denied("REVISION_CONFLICT", () => conflict.SubmitAsync(currentEditor, stale));
            Require(conflict.HasConflict && Read(stale, title.Id).Text == "Forecast with confirmed details" &&
                (await Working(editor, 5)).Snapshot.Document is PresentationDocument deleted &&
                deleted.Slides[0].Objects.All(item => item.Id != title.Id), "The deleted object lost its recovery evidence or returned in the service.");
        }

        var protectedKey = Guid.NewGuid();
        await otherGrant.AcquirePresentationWriteLeaseAsync(5, protectedKey);
        await owner.RevokeLinkAsync(document.Id, alternate.Link.Id);
        currentEditor = await client.OpenAsync(address);
        var structure = await Working(currentEditor, 5);
        using (var addition = WorksSharedDraft.Create(Path.Combine(folder, "structure.shared"), currentEditor))
        {
            var deck = (PresentationDocument)structure.Snapshot.Document;
            var blank = new Slide(Guid.NewGuid(), "#FFFFFF", []);
            structure.Execute(EditCommand.Create(structure.Snapshot, new SetSlides(deck.Slides.Add(blank))));
            int previousLeases = transport.GrantCount;
            Require((await addition.SubmitAsync(currentEditor, structure))?.Revision == 6 &&
                transport.GrantCount == previousLeases + 1, "A structural desktop draft did not acquire its lease after revocation.");
        }

        await owner.RevokeLinkAsync(document.Id, grant.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => editor.DownloadPresentationMergeSnapshotAsync(transport.ReplayedKey, Stream.Null));
        Console.WriteLine("Verified presentation position and text merge, pinned replay and local-only undo, deletion conflict recovery, lease expiry and live revocation.");

        async Task UpdateOwner(long revision, Func<PresentationDocument, PresentationDocument> update)
        {
            var prior = (PresentationDocument)(await Working(editor, revision)).Snapshot.Document;
            await owner.ApplyCommandsAsync(document.Id, new(revision, Guid.NewGuid(), [new SetSlides(update(prior).Slides)]));
        }
    }

    private static async Task<DocumentSession> Working(WorksSharedDocumentSession session, long revision)
    {
        using var bytes = new MemoryStream();
        await session.DownloadEditingSnapshotAsync(revision, bytes);
        bytes.Position = 0;
        return await DocumentStore.OpenAsync(bytes, "editing.jwork");
    }

    private static SlideObject Read(DocumentSession session, Guid id) =>
        ((PresentationDocument)session.Snapshot.Document).Slides[0].Objects.Single(item => item.Id == id);

    private static void Change(DocumentSession session, Guid id, Func<SlideObject, SlideObject> change)
    {
        var snapshot = session.Snapshot;
        var adjusted = Replace((PresentationDocument)snapshot.Document, id, change);
        session.Execute(EditCommand.Create(snapshot, new SetSlides(adjusted.Slides)));
    }

    private static PresentationDocument Replace(PresentationDocument deck, Guid id, Func<SlideObject, SlideObject> change)
    {
        var slide = deck.Slides[0];
        var item = slide.Objects.Single(value => value.Id == id);
        return deck with { Slides = deck.Slides.SetItem(0, slide with { Objects = slide.Objects.Replace(item, change(item)) }) };
    }

    private sealed class MergeTransport() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        internal bool Drop { get; set; }
        internal int GrantCount { get; private set; }
        internal Guid ReplayedKey { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (response.IsSuccessStatusCode && request.Method == HttpMethod.Put &&
                request.RequestUri?.AbsolutePath.EndsWith("/editing/presentation-lease", StringComparison.Ordinal) == true)
                GrantCount++;
            if (!Drop || !response.IsSuccessStatusCode ||
                request.RequestUri?.AbsolutePath.EndsWith("/editing/merge-presentation", StringComparison.Ordinal) != true)
                return response;
            Drop = false;
            ReplayedKey = Guid.Parse(request.Headers.GetValues("Idempotency-Key").Single());
            response.Dispose();
            throw new HttpRequestException("Simulated a lost presentation merge response.");
        }
    }
}
