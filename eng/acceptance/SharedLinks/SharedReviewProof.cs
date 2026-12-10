using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SharedReviewProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, HttpClient anonymousHttp)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var reviewer = new WorksSharedDocumentClient(memberHttp);
        var guest = new WorksSharedDocumentClient(anonymousHttp);
        var space = new WorksFileSpaceClient(ownerHttp);
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        const string commentBody = "A scoped comment on the launch date.";

        using var textInput = new MemoryStream(Encoding.UTF8.GetBytes("The launch date is Thursday.\nThe second paragraph is separate."));
        var word = await owner.ImportAsync(textInput, "Scoped review.txt", Guid.NewGuid());
        var readGrant = await owner.CreateLinkAsync(word.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expires));
        var viewer = await guest.OpenAsync(Address(readGrant));
        await Denied("SHARE_PERMISSION_DENIED", () => viewer.ReadReviewAsync());
        var wordGrant = await owner.CreateLinkAsync(word.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, expires));
        var wordReview = await reviewer.OpenAsync(Address(wordGrant));
        var paragraph = await wordReview.ReadReviewAsync();
        Require(paragraph.TargetCount >= 2 && paragraph.Target is { Excerpt: not null }, "Word body paragraphs were not addressable for review.");
        await Denied("SHARE_PERMISSION_DENIED", () => wordReview.DownloadEditingSnapshotAsync(0, Stream.Null));
        await Denied("SHARE_PERMISSION_DENIED", () => wordReview.DownloadAsync(Stream.Null));
        var request = new RemoteReviewPost(paragraph.Revision, Guid.NewGuid(), paragraph.Target!.Id, commentBody, Quote: "launch date");
        await Denied("SHARE_PERMISSION_DENIED", () => viewer.PostReviewAsync(request));
        var accepted = await wordReview.PostReviewAsync(request);
        Require(accepted.Revision == 1 && accepted.ModelId == word.CurrentVersion.ModelId, "A Word review changed the model identity or sequence.");
        Require((await wordReview.PostReviewAsync(request)).Sha256 == accepted.Sha256, "Repeating a review write was not idempotent.");
        await Denied("IDEMPOTENCY_CONFLICT", () => wordReview.PostReviewAsync(request with { Body = "A different body." }));
        var messages = await wordReview.ReadReviewAsync();
        Require(messages.Messages is [{ Body: commentBody, IsReply: false, Author: var author }] && author.StartsWith("审阅者 ", StringComparison.Ordinal),
            "The scoped Word post did not retain its content and authenticated reviewer alias.");
        Guid thread = messages.Messages[0].ThreadId;
        var other = await wordReview.ReadReviewAsync(position: 2);
        await Denied("REVISION_CONFLICT", () => wordReview.PostReviewAsync(new(1, Guid.NewGuid(), other.Target!.Id, "Wrong location.", ThreadId: thread)));
        await Denied("REVISION_CONFLICT", () => wordReview.PostReviewAsync(request with { IdempotencyKey = Guid.NewGuid() }));
        await Denied("INVALID_ARGUMENT", () => wordReview.PostReviewAsync(new(1, Guid.NewGuid(), paragraph.Target.Id, "Invalid quote.", Quote: "missing text")));
        await wordReview.PostReviewAsync(new(1, Guid.NewGuid(), paragraph.Target.Id, "Reply from the same scoped reviewer.", ThreadId: thread));
        using (var saved = new MemoryStream())
        {
            await owner.DownloadAsync(word.Id, saved);
            saved.Position = 0;
            await using var document = await WorksSdk.OpenAsync(saved, new("review.jwork"));
            var model = (TextDocument)document.GetSnapshot().Document;
            Require(model.CommentThreads.Single().Anchor.OriginalQuote == "launch date" &&
                model.CommentThreads[0].Messages.Length == 2 && model.Paragraphs[0].Text == "The launch date is Thursday.",
                "Word review did not persist its quoted anchor and reply without altering document text.");
        }

        var sheet = Worksheet.Create("Visible") with { ManuallyHiddenRows = [0] };
        var hidden = Worksheet.Create("Hidden sheet fixture") with { Visibility = WorksheetVisibility.Hidden };
        await using var book = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet, hidden]));
        var workbook = await ImportWorksAsync(owner, book, "Scoped workbook.jwork");
        var sheetGrant = await owner.CreateLinkAsync(workbook.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.Comment, expires));
        var cellReview = await guest.OpenAsync(Address(sheetGrant));
        var anchor = await cellReview.ReadReviewAsync();
        Require(anchor.TargetCount == 1 && anchor.Target is { Cell: "A2", Excerpt: null },
            "The workbook exposed a hidden sheet or selected a hidden row.");
        await Denied("INVALID_ARGUMENT", () => cellReview.ReadReviewAsync(cell: "B1"));
        await Denied("REVISION_CONFLICT", () => cellReview.PostReviewAsync(new(0, Guid.NewGuid(), hidden.Id, "Hidden sheet.", Cell: "B2")));
        await cellReview.PostReviewAsync(new(0, Guid.NewGuid(), sheet.Id, "Check the table header.", Cell: "B2"));
        var cellMessages = await cellReview.ReadReviewAsync(cell: "B2");
        var cellRoot = cellMessages.Messages.Single();
        Require(cellRoot.Author.StartsWith("访客 ", StringComparison.Ordinal), "The workbook review did not assign a guest alias.");
        await cellReview.PostReviewAsync(new(1, Guid.NewGuid(), sheet.Id, "Header verified.", Cell: "B2", ThreadId: cellRoot.ThreadId));
        Require((await cellReview.ReadReviewAsync(cell: "B2")).Messages is [{ IsReply: false }, { IsReply: true }],
            "The workbook cell did not persist its note and reply.");

        var first = new Slide(Guid.NewGuid(), null, []);
        var concealed = new Slide(Guid.NewGuid(), null, [], Hidden: true);
        var second = new Slide(Guid.NewGuid(), null, []);
        await using var slides = WorksSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, concealed, second]));
        var presentation = await ImportWorksAsync(owner, slides, "Scoped presentation.jwork");
        var slideGrant = await owner.CreateLinkAsync(presentation.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, expires));
        var slidesReview = await reviewer.OpenAsync(Address(slideGrant));
        var visible = await slidesReview.ReadReviewAsync(position: 2);
        Require(visible.TargetCount == 2 && visible.Target?.Id == second.Id, "The review catalog included a hidden slide.");
        await Denied("REVISION_CONFLICT", () => slidesReview.PostReviewAsync(new(0, Guid.NewGuid(), concealed.Id, "Hidden slide.")));
        await slidesReview.PostReviewAsync(new(0, Guid.NewGuid(), second.Id, "Review the final slide."));
        var slideRoot = (await slidesReview.ReadReviewAsync(position: 2)).Messages.Single();
        await slidesReview.PostReviewAsync(new(1, Guid.NewGuid(), second.Id, "Slide verified.", ThreadId: slideRoot.ThreadId));
        Require((await slidesReview.ReadReviewAsync(position: 2)).Messages.Length == 2, "The slide thread did not retain its reply.");

        var folder = await Change(new CreateRemoteFileFolder(null, null, "Review scope"));
        await Change(new MoveRemoteFile(word.Id, null, folder.AffectedId));
        var folderLink = await space.CreateFolderLinkAsync(folder.AffectedId, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.Comment, expires));
        var folderSession = await new WorksSharedFolderClient(anonymousHttp)
            .OpenAsync(WorksSharedFolderClient.GetLinkAddress(origin, folderLink));
        var file = await folderSession.OpenFileAsync(word.Id);
        Require((await file.ReadReviewAsync()).Messages.Length == 2, "The folder-scoped comment grant could not open the discussion.");
        await Change(new MoveRemoteFile(word.Id, null, null));
        await Denied("SHARE_UNAVAILABLE", () => file.ReadReviewAsync());
        await Denied("SHARE_UNAVAILABLE", () => file.PostReviewAsync(request));

        var wordEditGrant = await owner.CreateLinkAsync(word.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
        var wordEditor = await reviewer.OpenAsync(Address(wordEditGrant));
        var wordCycle = await VerifyResolutionAsync(wordEditor, wordReview, await wordEditor.ReadReviewAsync());
        await VerifyWordRepairAsync(owner, word.Id, wordEditor, wordReview, wordCycle);
        await owner.RevokeLinkAsync(word.Id, wordEditGrant.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => wordEditor.ReadDetachedReviewAsync());
        await Denied("SHARE_UNAVAILABLE", () => wordEditor.SetReviewThreadResolvedAsync(
            new(wordCycle, Guid.NewGuid(), paragraph.Target.Id, thread, true)));

        var sheetEditGrant = await owner.CreateLinkAsync(workbook.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
        var sheetEditor = await reviewer.OpenAsync(Address(sheetEditGrant));
        var sheetPage = await sheetEditor.ReadReviewAsync(cell: "B2");
        await Denied("INVALID_ARGUMENT", () => sheetEditor.SetReviewThreadResolvedAsync(
            new(sheetPage.Revision, Guid.NewGuid(), sheet.Id, cellRoot.ThreadId, true, Cell: "B1")));
        await VerifyResolutionAsync(sheetEditor, cellReview, sheetPage);

        var slideEditGrant = await owner.CreateLinkAsync(presentation.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
        var slideEditor = await reviewer.OpenAsync(Address(slideEditGrant));
        var slidePage = await slideEditor.ReadReviewAsync(position: 2);
        await Denied("REVISION_CONFLICT", () => slideEditor.SetReviewThreadResolvedAsync(
            new(slidePage.Revision, Guid.NewGuid(), concealed.Id, slideRoot.ThreadId, true)));
        await VerifyResolutionAsync(slideEditor, slidesReview, slidePage);

        await owner.RevokeLinkAsync(word.Id, wordGrant.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => wordReview.ReadReviewAsync());
        await Denied("SHARE_UNAVAILABLE", () => wordReview.PostReviewAsync(request));
        Console.WriteLine("Verified Word quote anchors, visible Excel cells and PowerPoint slides, reviewer attribution, replies, conflicts, replay and revocation.");
        Console.WriteLine("SHARED_REVIEW_WORKFLOW_OK");

        Uri Address(RemoteCreatedLink link) => WorksSharedDocumentClient.GetLinkAddress(origin, link);
        async Task<RemoteFileSpaceResult> Change(RemoteFileSpaceChange change) =>
            await space.ApplyAsync(new((await space.GetAsync()).Revision, change));
    }

    private static async Task<long> VerifyResolutionAsync(WorksSharedDocumentSession editor, WorksSharedDocumentSession reviewer, RemoteReviewPage before)
    {
        Require(before is { CanManageThreads: true, Target: not null } && before.Messages is [{ IsResolved: false }, { IsReply: true }],
            "The editor could not manage the two-message review thread.");
        var target = before.Target!;
        var update = new RemoteReviewResolution(before.Revision, Guid.NewGuid(), target.Id, before.Messages[0].ThreadId, true, target.Cell);
        await Denied("SHARE_PERMISSION_DENIED", () => reviewer.SetReviewThreadResolvedAsync(update));
        await Denied("REVISION_CONFLICT", () => editor.SetReviewThreadResolvedAsync(update with { ThreadId = Guid.NewGuid() }));
        var resolved = await editor.SetReviewThreadResolvedAsync(update);
        var replay = await editor.SetReviewThreadResolvedAsync(update);
        Require(resolved.Revision == before.Revision + 1 && replay.Revision == resolved.Revision && replay.Sha256 == resolved.Sha256,
            "Resolving a thread did not return an idempotent revision.");
        await Denied("IDEMPOTENCY_CONFLICT", () => editor.SetReviewThreadResolvedAsync(update with { Resolved = false }));
        await Denied("REVISION_CONFLICT", () => editor.SetReviewThreadResolvedAsync(update with { IdempotencyKey = Guid.NewGuid() }));
        var readerPage = await reviewer.ReadReviewAsync(before.Position, target.Cell);
        Require(!readerPage.CanManageThreads && readerPage.Messages.AsSpan().SequenceEqual(
            before.Messages.Select(message => message with { IsResolved = true }).ToArray()),
            "Resolving a thread changed its messages or exposed workflow permission to the reviewer.");
        var reopened = await editor.SetReviewThreadResolvedAsync(update with
        {
            BaseRevision = resolved.Revision, IdempotencyKey = Guid.NewGuid(), Resolved = false
        });
        var after = await editor.ReadReviewAsync(before.Position, target.Cell);
        Require(reopened.Revision == resolved.Revision + 1 && after.Revision == reopened.Revision &&
            after.Messages.AsSpan().SequenceEqual(before.Messages.AsSpan()), "Reopening changed the thread messages.");
        return reopened.Revision;
    }

    private static async Task VerifyWordRepairAsync(WorksDocumentClient owner, Guid documentId, WorksSharedDocumentSession editor,
        WorksSharedDocumentSession reviewer, long reopenedRevision)
    {
        using var saved = new MemoryStream();
        await owner.DownloadAsync(documentId, saved);
        saved.Position = 0;
        await using var document = await WorksSdk.OpenAsync(saved, new("review.jwork"));
        var original = (TextDocument)document.GetSnapshot().Document;
        var thread = original.CommentThreads.Single();
        Require(!thread.Resolved && thread.History is [{ Resolved: true }, { Resolved: false }] &&
            thread.History.All(entry => entry.Author.StartsWith("审阅者 ", StringComparison.Ordinal)) &&
            original.Paragraphs[0].Text == "The launch date is Thursday.",
            "Word workflow did not retain editor attribution, status history or paragraph content.");

        var removed = await owner.ApplyCommandsAsync(documentId, new(reopenedRevision, Guid.NewGuid(),
            [new ReplaceParagraphs(original.Paragraphs.RemoveAt(0))]));
        var current = await editor.ReadReviewAsync();
        var detached = await editor.ReadDetachedReviewAsync();
        Require(current.Revision == removed.Revision && current.DetachedThreadCount == 1 && current.Messages.IsEmpty &&
            detached is { IsDetached: true, TargetCount: 1, Target: { CanPost: false, Excerpt: "launch date", Label: "原段落已删除" } } &&
            detached.Target.Id == thread.Id && detached.Messages.Select(message => message.Id).SequenceEqual(thread.Messages.Select(message => message.Id)),
            "Deleting the paragraph did not keep the thread and original quote in a separate review location.");
        Require((await reviewer.ReadReviewAsync()).DetachedThreadCount == 0, "A reviewer could see the count of detached anchors.");
        await Denied("SHARE_PERMISSION_DENIED", () => reviewer.ReadDetachedReviewAsync());
        var repair = new RemoteReviewAnchorRepair(detached.Revision, Guid.NewGuid(), current.Target!.Id, thread.Id, "second paragraph");
        await Denied("SHARE_PERMISSION_DENIED", () => reviewer.RepairReviewAnchorAsync(repair));
        await Denied("INVALID_ARGUMENT", () => editor.RepairReviewAnchorAsync(repair with { Quote = "missing text" }));
        var accepted = await editor.RepairReviewAnchorAsync(repair);
        var replay = await editor.RepairReviewAnchorAsync(repair);
        Require(replay.Revision == accepted.Revision && replay.Sha256 == accepted.Sha256,
            "Repeating an anchor repair did not return the same revision.");
        await Denied("REVISION_CONFLICT", () => editor.RepairReviewAnchorAsync(repair with
        {
            BaseRevision = accepted.Revision, IdempotencyKey = Guid.NewGuid()
        }));
        var attached = await editor.ReadReviewAsync();
        Require(attached.DetachedThreadCount == 0 && attached.Messages.Select(message => message.Id).SequenceEqual(thread.Messages.Select(message => message.Id)) &&
            (await editor.ReadDetachedReviewAsync()).TargetCount == 0, "A repaired thread did not return to the selected paragraph.");
        using var repaired = new MemoryStream();
        await owner.DownloadAsync(documentId, repaired);
        repaired.Position = 0;
        await using var reopened = await WorksSdk.OpenAsync(repaired, new("review.jwork"));
        var after = (TextDocument)reopened.GetSnapshot().Document;
        var restored = after.CommentThreads.Single();
        Require(restored.Anchor is { CanLocate: true, OriginalQuote: "second paragraph" } &&
            restored.Anchor.ParagraphId == original.Paragraphs[1].Id && restored.History.SequenceEqual(thread.History) &&
            after.Paragraphs.Single().Text == original.Paragraphs[1].Text,
            "The saved repair did not retain the explicit quote, thread history and document content.");
    }

    private static async Task<RemoteDocument> ImportWorksAsync(WorksDocumentClient owner, WorksSession source, string name)
    {
        using var bytes = new MemoryStream();
        await source.SaveCopyAsync(bytes, DocumentFormat.Works);
        bytes.Position = 0;
        return await owner.ImportAsync(bytes, name, Guid.NewGuid());
    }
}
