using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class InboxProof
{
    private const string ProofFile = "inbox-restart.txt";

    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, HttpClient foreignHttp,
        HttpClient anonymousHttp, string proofDirectory)
    {
        var subject = Guid.Parse(Environment.GetEnvironmentVariable("WORKS_LINK_MEMBER_ID")!);
        var owner = new WorksDocumentClient(ownerHttp);
        var memberFiles = new WorksDocumentClient(memberHttp);
        var inbox = new WorksInboxClient(memberHttp);
        var registered = new WorksSharedDocumentClient(ownerHttp);
        var guest = new WorksSharedDocumentClient(anonymousHttp);
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        var grant = new RemoteShareRequest(subject, RemoteDocumentRole.Reader);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("Document with a review inbox."));
        var word = await owner.ImportAsync(input, "Inbox review.txt", Guid.NewGuid());
        await Task.WhenAll(owner.ShareAsync(word.Id, grant), owner.ShareAsync(word.Id, grant));
        var invitation = (await Notices(word.Id)).Single();
        Require(invitation is { Kind: RemoteInboxEventKind.DocumentShared, IsRead: false, Revision: 0, Sender: "Inbox owner" },
            "A repeated direct share did not produce exactly one invitation with its sender and revision.");
        await inbox.MarkReadAsync(new(Ids: [invitation.Id]));
        await inbox.MarkReadAsync(new(Ids: [invitation.Id]));
        Require((await Notices(word.Id)).Single().IsRead, "Acknowledging a direct share was not idempotent.");

        var anyone = await owner.CreateLinkAsync(word.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.Comment, expiry));
        var reviewed = await registered.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, anyone));
        var asGuest = await guest.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, anyone));
        var asForeign = await new WorksSharedDocumentClient(foreignHttp).OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, anyone));
        var before = await reviewed.ReadReviewAsync();
        var recipients = await reviewed.ListReviewRecipientsAsync();
        Require(before.CanMention && recipients.Recipients is [{ Name: "Inbox member", SubjectId: var eligible }] && eligible == subject,
            "The reviewer catalogue included a subject without a direct grant or omitted the permitted recipient.");
        Require(!(await asGuest.ReadReviewAsync()).CanMention && !(await asForeign.ReadReviewAsync()).CanMention,
            "An unregistered reviewer was offered the document's recipient catalogue.");
        await Denied("SHARE_PERMISSION_DENIED", () => asGuest.ListReviewRecipientsAsync());
        await Denied("SHARE_PERMISSION_DENIED", () => asForeign.ListReviewRecipientsAsync());

        var mention = new RemoteReviewPost(before.Revision, Guid.NewGuid(), before.Target!.Id, "Please review this passage.")
        { MentionedSubjects = [subject] };
        await Denied("REVIEW_RECIPIENT_UNAVAILABLE", () => asGuest.PostReviewAsync(mention));
        await Denied("REVIEW_RECIPIENT_UNAVAILABLE", () => asForeign.PostReviewAsync(mention));
        await Denied("REVIEW_RECIPIENT_UNAVAILABLE", () => reviewed.PostReviewAsync(mention with { MentionedSubjects = [Guid.NewGuid()] }));
        Require((await reviewed.ReadReviewAsync()).Revision == before.Revision, "A rejected recipient still posted a comment.");
        var replies = await Task.WhenAll(reviewed.PostReviewAsync(mention), reviewed.PostReviewAsync(mention));
        Require(replies.All(value => value.Revision == 1), "A replayed mention created more than one document revision.");
        var delivered = (await Notices(word.Id)).Single(item => item.Kind == RemoteInboxEventKind.ReviewMention);
        Require(delivered.Revision == 1 && !delivered.IsRead && (await new WorksInboxClient(foreignHttp).GetAsync()).Items.IsEmpty,
            "The mention did not reach the allowed account once or crossed the tenant boundary.");
        var outsider = new WorksInboxClient(anonymousHttp);
        await Denied("AUTH_REQUIRED", () => outsider.GetAsync());

        var initial = await inbox.GetAsync();
        var paused = await inbox.SetPreferencesAsync(new(initial.PreferencesVersion, new(DocumentShares: false, QuietUntil: DateTimeOffset.UtcNow.AddHours(1))));
        Require(paused is { Preferences.DocumentShares: false, Preferences.QuietUntil: not null },
            "The inbox could not configure share opt-out and quiet hours.");
        await Denied("INBOX_PREFERENCES_CONFLICT", () => inbox.SetPreferencesAsync(new(initial.PreferencesVersion, new(ReviewMentions: false))));
        var held = await reviewed.PostReviewAsync(mention with { BaseRevision = 1, IdempotencyKey = Guid.NewGuid(), Body = "Hold for later review." });
        Require((await Notices(word.Id)).All(item => item.Revision != held.Revision), "A notification appeared during quiet hours.");
        var resumed = await inbox.SetPreferencesAsync(new(paused.PreferencesVersion, paused.Preferences with { QuietUntil = null }));
        Require(resumed.Items.Any(item => item.DocumentId == word.Id && item.Revision == held.Revision && !item.IsRead),
            "Resuming delivery lost the held notification.");

        await VerifyFormatAsync(new WorkbookDocument(Guid.NewGuid(), [Worksheet.Create("Sheet1")]), "Inbox workbook.jwork");
        await VerifyFormatAsync(new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), null, [])]), "Inbox slides.jwork");
        using (var pdf = new MemoryStream(SharedPdfReviewProof.PageFixture()))
            await VerifyMentionAsync(await owner.ImportAsync(pdf, "Inbox markup.pdf", Guid.NewGuid()), pdfPage: 2);

        var allRead = await inbox.MarkReadAsync(new(All: true));
        Require(allRead.UnreadCount == 0 && allRead.Items.Single(item => item.Id == delivered.Id).IsRead,
            "Bulk acknowledgement did not include the delivered mention.");
        var unsubscribed = await inbox.SetPreferencesAsync(new(allRead.PreferencesVersion, allRead.Preferences with { ReviewMentions = false }));
        var noNotice = await reviewed.PostReviewAsync(mention with { BaseRevision = 2, IdempotencyKey = Guid.NewGuid(), Body = "Still a valid comment." });
        Require((await Notices(word.Id)).All(item => item.Revision != noNotice.Revision),
            "A new mention was delivered after the recipient opted out.");
        Require((await reviewed.ReadReviewAsync()).Messages.Any(message => message.Body == "Still a valid comment."),
            "The recipient's private preference blocked or altered comment posting.");

        using var otherInput = new MemoryStream(Encoding.UTF8.GetBytes("Separate scope for revoked notifications."));
        var revoked = await owner.ImportAsync(otherInput, "Revoked inbox scope.txt", Guid.NewGuid());
        var shareOnly = await inbox.SetPreferencesAsync(new(unsubscribed.PreferencesVersion, unsubscribed.Preferences with { DocumentShares = true }));
        await owner.ShareAsync(revoked.Id, grant);
        var revokedNotice = (await Notices(revoked.Id)).Single();
        await owner.RevokeAsync(revoked.Id, subject);
        Require((await Notices(revoked.Id)).Length == 0, "A revoked file still appeared in the inbox.");
        await Denied("DOCUMENT_NOT_FOUND", () => memberFiles.DownloadAsync(revoked.Id, Stream.Null, revokedNotice.Revision));
        var afterRevocation = await inbox.SetPreferencesAsync(new(shareOnly.PreferencesVersion, shareOnly.Preferences with { DocumentShares = false }));
        await owner.ShareAsync(revoked.Id, grant);
        Require((await Notices(revoked.Id)).Length == 0, "A revoked invitation resurfaced after granting access with share delivery disabled.");
        Require(afterRevocation.Preferences is { DocumentShares: false, ReviewMentions: false }, "Final inbox settings did not persist.");
        await File.WriteAllLinesAsync(Path.Combine(proofDirectory, ProofFile), [word.Id.ToString("D"), delivered.Id.ToString("D")]);
        Console.WriteLine("WORKS_INBOX_DELIVERY_OK");

        async Task<RemoteInboxItem[]> Notices(Guid document) =>
            (await inbox.GetAsync()).Items.Where(item => item.DocumentId == document).ToArray();

        async Task VerifyFormatAsync(OfficeDocument model, string name)
        {
            await using var session = WorksSdk.FromDocument(model);
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, DocumentFormat.Works);
            stream.Position = 0;
            await VerifyMentionAsync(await owner.ImportAsync(stream, name, Guid.NewGuid()));
        }

        async Task VerifyMentionAsync(RemoteDocument document, int? pdfPage = null)
        {
            await owner.ShareAsync(document.Id, grant);
            Require((await Notices(document.Id)).Length == 0, "A new grant bypassed the share opt-out.");
            var link = await owner.CreateLinkAsync(document.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, expiry));
            var review = await registered.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, link));
            var target = await review.ReadReviewAsync(pdfPage ?? 1);
            var version = await review.PostReviewAsync(new(target.Revision, Guid.NewGuid(), target.Target!.Id, "Review the new document.",
                Cell: target.Target.Cell)
            {
                PdfPlacement = pdfPage is { } pageNumber ? new(pageNumber) : null,
                MentionedSubjects = [subject]
            });
            Require((await Notices(document.Id)).Single() is { Kind: RemoteInboxEventKind.ReviewMention, IsRead: false } item &&
                item.Revision == version.Revision, "The comment notification was not linked to the committed revision.");
            var page = await review.ReadReviewAsync(target.Position, target.Target.Cell);
            var assignment = await review.AssignReviewTaskAsync(new(page.Revision, Guid.NewGuid(),
                new(page.Position, page.Target!.Id, page.Messages.Single().ThreadId, page.Target.Cell, page.Offset),
                subject, "Review the new document"));
            Require(assignment.Source.Anchor.Position == target.Position && assignment.Source.Anchor.Cell == target.Target.Cell &&
                assignment.Source.Revision == version.Revision && assignment.Source.Excerpt == "Review the new document." &&
                (await Notices(document.Id)).Any(item => item.ReviewTaskId == assignment.Id),
                "A workbook, slide or PDF task lost its original review location or notification.");
        }
    }

    internal static async Task VerifyRestartAsync(HttpClient memberHttp, string proofDirectory)
    {
        var ids = await File.ReadAllLinesAsync(Path.Combine(proofDirectory, ProofFile));
        var page = await new WorksInboxClient(memberHttp).GetAsync();
        Require(page.Preferences is { DocumentShares: false, ReviewMentions: false, QuietUntil: null } &&
            page.Items.Single(item => item.Id == Guid.Parse(ids[1])) is { DocumentId: var document, IsRead: true } &&
            document == Guid.Parse(ids[0]), "Restart lost notification preferences, read receipts or the source document.");
        Console.WriteLine("WORKS_INBOX_RESTART_OK");
    }
}
