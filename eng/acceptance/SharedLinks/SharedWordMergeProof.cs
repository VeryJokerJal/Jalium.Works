using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SharedWordMergeProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, string directory)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        using var interruptions = new MergeResponseLoss();
        using var network = new HttpClient(interruptions, disposeHandler: false) { BaseAddress = origin };
        network.DefaultRequestHeaders.Authorization = memberHttp.DefaultRequestHeaders.Authorization;
        var member = new WorksSharedDocumentClient(network);
        var source = new TextDocument(Guid.NewGuid(), [
            TextParagraph.Create("alpha / middle / omega"),
            TextParagraph.Create("Local paragraph."),
            TextParagraph.Create("Waiting for more."),
            TextParagraph.Create("Remote appendix.")
        ], new PageSetup());
        var p = source.Paragraphs;
        await using var initial = WorksSdk.FromDocument(source);
        using var package = new MemoryStream();
        await initial.SaveCopyAsync(package, DocumentFormat.Works);
        package.Position = 0;
        var doc = await owner.ImportAsync(package, "Two writers.jwork", Guid.NewGuid());
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var grant = await owner.CreateLinkAsync(doc.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
        var address = WorksSharedDocumentClient.GetLinkAddress(origin, grant);
        var link = await member.OpenAsync(address);
        Require(link.Document.SupportsWordReconciliation, "The shared Word grant did not advertise supported merging.");
        using var original = new MemoryStream();
        await link.DownloadEditingSnapshotAsync(0, original);
        original.Position = 0;
        var working = await DocumentStore.OpenAsync(original, "fixture.jwork");
        string file = Path.Combine(directory, "word-merge.shared");
        using (var draft = WorksSharedDraft.Create(file, link))
        {
            Replace(working, new(p[0].Id, 0, "alpha", "begin"),
                new(p[0].Id, 17, "omega", "ending"),
                new(p[1].Id, 0, "Local", "Member"));
            var changed = await owner.ApplyCommandsAsync(doc.Id, new(0, Guid.NewGuid(),
                [new ReplaceTextRanges([new(p[0].Id, 8, "middle", "reviewed")], "Owner", DateTimeOffset.UtcNow)]));
            Require(changed.Revision == 1, "The owner revision was not accepted.");
            var annotation = Guid.NewGuid();
            await owner.ApplyCommandsAsync(doc.Id, new(1, Guid.NewGuid(), [
                new AddTextComment(annotation, p[0].Id, 8, 8, new(Guid.NewGuid(), "Reviewer", "Confirm the reviewed text."))
            ]));

            interruptions.DropNext = true;
            try
            {
                await draft.SubmitAsync(link, working);
                throw new InvalidOperationException("The simulated response interruption did not occur.");
            }
            catch (HttpRequestException) when (interruptions.MergeKey != Guid.Empty) { }
            Require(draft.HasPendingSubmission && draft.BaseRevision == 0 && File.Exists(file),
                "The interrupted merge did not preserve its replay information.");
            var accepted = await owner.GetAsync(doc.Id);
            Require(accepted.CurrentVersion is { Revision: 3, RebasedFromRevision: 0 },
                "The interrupted merge did not produce exactly one accepted version.");
            Replace(working, new TextRangeReplacement(p[2].Id, 0, "Waiting", "Ready"));
            await draft.CheckpointAsync(working);
        }

        await owner.ApplyCommandsAsync(doc.Id, new(3, Guid.NewGuid(),
            [new ReplaceTextRanges([new(p[3].Id, 0, "Remote", "Updated")], "Owner", DateTimeOffset.UtcNow)]));
        var resumed = await WorksSharedDraft.OpenAsync(file);
        using (var draft = resumed.Draft)
        {
            var reopened = await member.OpenAsync(address);
            var receipt = await draft.SubmitAsync(reopened, resumed.Session);
            Require(receipt is { Revision: 3, RebasedFromRevision: 0 } && resumed.Session.IsDirty && draft.BaseRevision == 3,
                "Replay did not load the exact acknowledged merge while retaining the later local edit.");
            var combined = (TextDocument)resumed.Session.Snapshot.Document;
            Require(combined.Paragraphs[0].Text == "begin / reviewed / ending" && combined.Paragraphs[1].Text == "Member paragraph." &&
                combined.Paragraphs[2].Text == "Ready for more.",
                "The recovered merge lost one of the independent edits.");
            var anchor = combined.CommentThreads.Single().Anchor;
            Require(anchor.CanLocate && anchor.ParagraphId == p[0].Id &&
                combined.Paragraphs[0].Text.Substring(anchor.Start, anchor.Length) == "reviewed",
                "The review anchor changed to unrelated text.");

            Require(resumed.Session.Undo() && Text(resumed.Session, 2) == "Waiting for more." &&
                Text(resumed.Session, 0) == "begin / reviewed / ending", "Undo did not first remove the later, local-only edit.");
            Require(resumed.Session.Undo() && Text(resumed.Session, 0) == "alpha / reviewed / omega" &&
                Text(resumed.Session, 1) == "Local paragraph.", "Undo from the merged revision rolled back the owner's work.");
            Require(resumed.Session.Redo() && resumed.Session.Redo(), "The merged changes did not remain redoable.");

            var next = await draft.SubmitAsync(reopened, resumed.Session);
            Require(next is { Revision: 5, RebasedFromRevision: 3 } && !resumed.Session.IsDirty &&
                Text(resumed.Session, 2) == "Ready for more." && Text(resumed.Session, 3) == "Updated appendix.",
                "The follow-up commit did not retain the local and remote changes from after the first merge.");

            var other = await owner.CreateLinkAsync(doc.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
            var alternate = await member.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, other));
            await Denied("MERGE_RECEIPT_NOT_FOUND",
                () => alternate.DownloadWordMergeSnapshotAsync(interruptions.MergeKey, Stream.Null));
            var ownerSession = await new WorksSharedDocumentClient(ownerHttp).OpenAsync(address);
            await Denied("MERGE_RECEIPT_NOT_FOUND",
                () => ownerSession.DownloadWordMergeSnapshotAsync(interruptions.MergeKey, Stream.Null));
            await owner.RevokeLinkAsync(doc.Id, grant.Link.Id);
            await Denied("SHARE_UNAVAILABLE",
                () => reopened.DownloadWordMergeSnapshotAsync(interruptions.MergeKey, Stream.Null, before: true));
        }
        Console.WriteLine("Verified independent Word edits, stable review anchors, merged receipt replay after restart and new revisions, local-only undo, and scoped receipt access.");
    }

    private static void Replace(DocumentSession session, params TextRangeReplacement[] edits) =>
        session.Execute(EditCommand.Create(session.Snapshot, new ReplaceTextRanges([.. edits], "Member", DateTimeOffset.UtcNow)));

    private static string Text(DocumentSession session, int paragraph) =>
        ((TextDocument)session.Snapshot.Document).Paragraphs[paragraph].Text;

    private sealed class MergeResponseLoss() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        internal bool DropNext { get; set; }
        internal Guid MergeKey { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!DropNext || !response.IsSuccessStatusCode || request.RequestUri?.AbsolutePath.EndsWith("/editing/merge",
                StringComparison.Ordinal) != true) return response;
            DropNext = false;
            MergeKey = Guid.Parse(request.Headers.GetValues("Idempotency-Key").Single());
            response.Dispose();
            throw new HttpRequestException("Simulated interruption after a successful Word merge.");
        }
    }
}
