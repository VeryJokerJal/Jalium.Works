using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SharedSynchronizationProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, string directory)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        using var delayed = new DelayedTransport();
        using var client = new HttpClient(delayed, disposeHandler: false) { BaseAddress = origin };
        client.DefaultRequestHeaders.Authorization = memberHttp.DefaultRequestHeaders.Authorization;
        var firstClient = new WorksSharedDocumentClient(client);
        var secondClient = new WorksSharedDocumentClient(ownerHttp);

        var first = TextParagraph.Create("Budget draft");
        var second = TextParagraph.Create("Waiting");
        var model = ((TextDocument)DocumentFactory.Create(DocumentKind.Text)) with { Paragraphs = [first, second] };
        await using var source = WorksSdk.FromDocument(model);
        using var content = new MemoryStream();
        await source.SaveCopyAsync(content, DocumentFormat.Works);
        content.Position = 0;
        var file = await owner.ImportAsync(content, "Live document.jwork", Guid.NewGuid());
        var link = await owner.CreateLinkAsync(file.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit,
            DateTimeOffset.UtcNow.AddHours(1)));
        var address = WorksSharedDocumentClient.GetLinkAddress(origin, link);
        var a = await firstClient.OpenAsync(address);
        var b = await secondClient.OpenAsync(address);
        var aDocument = await Open(a, 0);
        var bDocument = await Open(b, 0);
        string offline = Path.Combine(directory, "live-editor-a.shared");
        using var aDraft = WorksSharedDraft.Create(offline, a);
        using var bDraft = WorksSharedDraft.Create(Path.Combine(directory, "live-editor-b.shared"), b);

        Change(aDocument, first.Id, "Budget", "Forecast");
        Require(await aDraft.SynchronizeAsync(a, aDocument) is { Submitted: true, Version.Revision: 1 },
            "The first synchronization did not submit its local edit.");
        Change(bDocument, second.Id, "Waiting", "Confirmed");
        Require(await bDraft.SynchronizeAsync(b, bDocument) is { Submitted: true, Version: { Revision: 2, RebasedFromRevision: 0 } },
            "A stale synchronization did not merge its independent edit.");
        Require(await aDraft.SynchronizeAsync(a, aDocument) is { Submitted: false, Version.Revision: 2, UndoHistoryTrimmed: false } &&
            Text(aDocument) == ("Forecast draft", "Confirmed") && Text(bDocument) == Text(aDocument),
            "The current head did not reach both editors with the local undo intact.");

        Require(aDocument.Undo() && Text(aDocument) == ("Budget draft", "Confirmed"),
            "Undo after receiving a revision changed the other editor's contribution.");
        delayed.Offline = true;
        await ExpectTransportFailure(() => aDraft.SynchronizeAsync(a, aDocument));
        Require(aDraft.HasPendingSubmission && File.Exists(offline) && aDraft.BaseRevision == 2,
            "The offline undo did not freeze its submission before contacting the service.");
        Change(aDocument, first.Id, "Budget draft", "Budget needs review");
        await aDraft.CheckpointAsync(aDocument);
        aDraft.Dispose();

        Change(bDocument, second.Id, "Confirmed", "Ready");
        Require(await bDraft.SynchronizeAsync(b, bDocument) is { Submitted: true, Version.Revision: 3 },
            "The active collaborator could not continue making revisions while the peer was offline.");
        delayed.Offline = false;
        delayed.DropMerge = true;
        var reopened = await WorksSharedDraft.OpenAsync(offline);
        using var recovered = reopened.Draft;
        var working = reopened.Session;
        var restoredConnection = await firstClient.OpenAsync(address);
        await ExpectTransportFailure(() => recovered.SynchronizeAsync(restoredConnection, working));
        Require(recovered.HasPendingSubmission && (await owner.GetAsync(file.Id)).CurrentVersion.Revision == 4,
            "The accepted response loss did not leave a replayable synchronization.");

        Require(await recovered.SynchronizeAsync(restoredConnection, working) is { Submitted: true, Version.Revision: 4 } &&
            Text(working) == ("Budget needs review", "Ready") && working.IsDirty,
            "Replaying the accepted undo lost newer local input or the remote text.");
        Require(await recovered.SynchronizeAsync(restoredConnection, working) is { Submitted: true, Version.Revision: 5 } &&
            await bDraft.SynchronizeAsync(b, bDocument) is { Submitted: false, Version.Revision: 5 } &&
            Text(working) == Text(bDocument) && !working.IsDirty && !bDocument.IsDirty,
            "The editors did not converge after the interrupted synchronization.");
        Require(await recovered.SynchronizeAsync(restoredConnection, working) is null &&
            (await owner.GetAsync(file.Id)).CurrentVersion.Revision == 5, "An idle sync created an extra service revision.");
        Console.WriteLine("Verified automatic sharing convergence, undo after receiving a peer revision, offline recovery and replay after a lost response.");
    }

    private static async Task ExpectTransportFailure(Func<Task> submit)
    {
        try
        {
            await submit();
            throw new InvalidOperationException("Expected interrupted synchronization.");
        }
        catch (HttpRequestException) { }
    }

    private static async Task<DocumentSession> Open(WorksSharedDocumentSession session, long revision)
    {
        using var content = new MemoryStream();
        await session.DownloadEditingSnapshotAsync(revision, content);
        content.Position = 0;
        return await DocumentStore.OpenAsync(content, "working.jwork");
    }

    private static void Change(DocumentSession session, Guid paragraph, string original, string next) =>
        session.Execute(EditCommand.Create(session.Snapshot, new ReplaceTextRanges([new(paragraph, 0, original, next)], "Editor", DateTimeOffset.UtcNow)));

    private static (string, string) Text(DocumentSession session)
    {
        var paragraphs = ((TextDocument)session.Snapshot.Document).Paragraphs;
        return (paragraphs[0].Text, paragraphs[1].Text);
    }

    private sealed class DelayedTransport() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        internal bool Offline { get; set; }
        internal bool DropMerge { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Offline) throw new HttpRequestException("Simulated offline editing.");
            var response = await base.SendAsync(request, token);
            if (!DropMerge || !response.IsSuccessStatusCode ||
                request.RequestUri?.AbsolutePath.EndsWith("/editing/merge", StringComparison.Ordinal) != true) return response;
            DropMerge = false;
            response.Dispose();
            throw new HttpRequestException("Simulated interruption after the synchronized merge was accepted.");
        }
    }
}
