using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SharedWorkbookMergeProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, string directory)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        using var interrupted = new MergeTransport();
        using var memberNetwork = new HttpClient(interrupted, disposeHandler: false) { BaseAddress = origin };
        memberNetwork.DefaultRequestHeaders.Authorization = memberHttp.DefaultRequestHeaders.Authorization;
        var member = new WorksSharedDocumentClient(memberNetwork);
        var sheet = Worksheet.Create("Sales") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("Product")).Add(new(0, 1), new("Quantity")).Add(new(0, 2), new("Total"))
                .Add(new(1, 0), new("Pear")).Add(new(1, 1), new("8")).Add(new(1, 2), new("=B2*2"))
                .Add(new(2, 0), new("Apple")).Add(new(2, 1), new("3")).Add(new(2, 2), new("=B3*2"))
                .Add(new(3, 0), new("Peach")).Add(new(3, 1), new("20")).Add(new(3, 2), new("=B4*2"))
        };
        await using var fixture = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var data = new MemoryStream();
        await fixture.SaveCopyAsync(data, DocumentFormat.Works);
        data.Position = 0;
        var document = await owner.ImportAsync(data, "Shared Sales.jwork", Guid.NewGuid());
        var options = new RemoteLinkOptions(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, DateTimeOffset.UtcNow.AddHours(1));
        var grant = await owner.CreateLinkAsync(document.Id, options);
        var address = WorksSharedDocumentClient.GetLinkAddress(origin, grant);
        var session = await member.OpenAsync(address);
        Require(session.Document.SupportsWorkbookReconciliation, "The editor link did not advertise workbook reconciliation.");
        var draftPath = Path.Combine(directory, "workbook-merge.shared");
        var working = await Working(session, 0);
        using (var draft = WorksSharedDraft.Create(draftPath, session))
        {
            var changedFormula = Edit(2, 2, "=B3+$B$2");
            working.Execute(EditCommand.Create(working.Snapshot, changedFormula));
            var layout = await owner.ApplyCommandsAsync(document.Id, new(0, Guid.NewGuid(), [
                new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Column, 1, 1),
                new SortRows(sheet.Id, new(new(1, 0), new(3, 3)), [new(2)])
            ]));
            Require(layout.Revision == 1, "The authoritative sort was not committed.");
            interrupted.Drop = true;
            try
            {
                await draft.SubmitAsync(session, working);
                throw new InvalidOperationException("Expected an interrupted workbook merge response.");
            }
            catch (HttpRequestException) when (interrupted.Key != Guid.Empty) { }
            Require(draft.HasPendingSubmission && draft.BaseRevision == 0 && File.Exists(draftPath),
                "The accepted merge was not recoverable.");
            Require((await owner.GetAsync(document.Id)).CurrentVersion is { Revision: 2, RebasedFromRevision: 0 },
                "The concurrent workbook edits were not committed as one new revision.");
            working.Execute(EditCommand.Create(working.Snapshot, Edit(3, 1, "21")));
            await draft.CheckpointAsync(working);
        }

        await owner.ApplyCommandsAsync(document.Id, new(2, Guid.NewGuid(), [Edit(1, 1, "Verified")]));
        var restored = await WorksSharedDraft.OpenAsync(draftPath);
        using (var draft = restored.Draft)
        {
            var recovered = restored.Session;
            var receipt = await draft.SubmitAsync(await member.OpenAsync(address), recovered);
            Require(receipt is { Revision: 2, RebasedFromRevision: 0 } && draft.BaseRevision == 2 && recovered.IsDirty,
                "A replay after a newer head did not restore its pinned result and new local edit.");
            Require(Read(recovered, 1, 0) == "Apple" && Read(recovered, 1, 3) == "=C2+$C$2" &&
                Read(recovered, 3, 2) == "21", "A sort, formula reference or later input targeted the wrong record.");
            Require(recovered.Undo() && Read(recovered, 3, 2) == "20" &&
                recovered.Undo() && Read(recovered, 1, 3) == "=C2*2" && Read(recovered, 1, 0) == "Apple",
                "Undo restored an earlier row layout or unrelated changes.");
            Require(recovered.Redo() && recovered.Redo(), "The merged cell writes were not redoable.");
            Require((await draft.SubmitAsync(session, recovered)) is { Revision: 4, RebasedFromRevision: 2 } &&
                !recovered.IsDirty && Read(recovered, 1, 1) == "Verified" && Read(recovered, 3, 2) == "21",
                "The subsequent reconciliation did not retain the separate server and local edits.");
        }

        interrupted.LegacySnapshot = true;
        using (var legacy = new MemoryStream())
        {
            await session.DownloadEditingSnapshotAsync(4, legacy);
            Require(!System.Text.Encoding.UTF8.GetString(legacy.ToArray()).Contains("\"coordinates\"", StringComparison.Ordinal),
                "A client without coordinate negotiation received the new workbook metadata.");
        }
        var stale = await Working(session, 4);
        using (var draft = WorksSharedDraft.Create(Path.Combine(directory, "workbook-deleted-row.shared"), session))
        {
            stale.Execute(EditCommand.Create(stale.Snapshot, Edit(1, 2, "99")));
            await owner.ApplyCommandsAsync(document.Id, new(4, Guid.NewGuid(), [
                Edit(2, 2, "3"), new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 1)
            ]));
            await Denied("REVISION_CONFLICT", () => draft.SubmitAsync(session, stale));
            var current = await Working(session, 5);
            Require(draft.HasConflict && Read(stale, 1, 2) == "99" && Read(current, 1, 0) == "Pear" && Read(current, 1, 2) == "3",
                "An edit to a removed record wrote to the surviving row with the same value.");
        }

        var other = await owner.CreateLinkAsync(document.Id, options);
        var unrelated = await member.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, other));
        await Denied("MERGE_RECEIPT_NOT_FOUND", () => unrelated.DownloadWorkbookMergeSnapshotAsync(interrupted.Key, Stream.Null));
        await owner.RevokeLinkAsync(document.Id, grant.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => session.DownloadWorkbookMergeSnapshotAsync(interrupted.Key, Stream.Null));
        Console.WriteLine("Verified Excel formulas and cell writes follow axis changes and sorting, scoped replay retains later edits and undo, and a deleted row retains the conflicting draft.");

        SetCells Edit(int row, int column, string value) =>
            new(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(row, column), new Cell(value)));
    }

    private static async Task<DocumentSession> Working(WorksSharedDocumentSession session, long revision)
    {
        using var bytes = new MemoryStream();
        await session.DownloadEditingSnapshotAsync(revision, bytes);
        bytes.Position = 0;
        return await DocumentStore.OpenAsync(bytes, "editing.jwork");
    }

    private static string? Read(DocumentSession session, int row, int column) =>
        ((WorkbookDocument)session.Snapshot.Document).Sheets[0].Cells.GetValueOrDefault(new CellAddress(row, column))?.Input;

    private sealed class MergeTransport() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        internal bool Drop { get; set; }
        internal bool LegacySnapshot { get; set; }
        internal Guid Key { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (LegacySnapshot && request.Method == HttpMethod.Get &&
                request.Headers.Remove("X-Works-Workbook-Coordinates")) LegacySnapshot = false;
            var response = await base.SendAsync(request, token);
            if (!Drop || !response.IsSuccessStatusCode ||
                request.RequestUri?.AbsolutePath.EndsWith("/editing/merge-workbook", StringComparison.Ordinal) != true)
                return response;
            Drop = false;
            Key = Guid.Parse(request.Headers.GetValues("Idempotency-Key").Single());
            response.Dispose();
            throw new HttpRequestException("Simulated loss of the workbook merge response.");
        }
    }
}
