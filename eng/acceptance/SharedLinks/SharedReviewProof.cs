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
        await owner.RevokeLinkAsync(word.Id, wordGrant.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => wordReview.ReadReviewAsync());
        await Denied("SHARE_UNAVAILABLE", () => wordReview.PostReviewAsync(request));
        Console.WriteLine("Verified Word quote anchors, visible Excel cells and PowerPoint slides, reviewer attribution, replies, conflicts, replay and revocation.");

        Uri Address(RemoteCreatedLink link) => WorksSharedDocumentClient.GetLinkAddress(origin, link);
        async Task<RemoteFileSpaceResult> Change(RemoteFileSpaceChange change) =>
            await space.ApplyAsync(new((await space.GetAsync()).Revision, change));
    }

    private static async Task<RemoteDocument> ImportWorksAsync(WorksDocumentClient owner, WorksSession source, string name)
    {
        using var bytes = new MemoryStream();
        await source.SaveCopyAsync(bytes, DocumentFormat.Works);
        bytes.Position = 0;
        return await owner.ImportAsync(bytes, name, Guid.NewGuid());
    }
}
