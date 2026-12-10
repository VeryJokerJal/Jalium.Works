using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class ReviewTasksProof
{
    private const string ProofFile = "review-task-restart.txt";
    private const string Body = "Confirm the launch date in this passage.";

    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, HttpClient foreignHttp,
        HttpClient anonymousHttp, string proofDirectory)
    {
        var member = Guid.Parse(Environment.GetEnvironmentVariable("WORKS_LINK_MEMBER_ID")!);
        var owner = new WorksDocumentClient(ownerHttp);
        var creator = new WorksReviewTaskClient(ownerHttp);
        var receiver = new WorksReviewTaskClient(memberHttp);
        var inbox = new WorksInboxClient(memberHttp);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("Launch the project Thursday.\nThe communications team has a separate note."));
        var word = await owner.ImportAsync(input, "Review task anchor.txt", Guid.NewGuid());
        await owner.ShareAsync(word.Id, new(member, RemoteDocumentRole.Reader));
        var link = await owner.CreateLinkAsync(word.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.Comment, DateTimeOffset.UtcNow.AddHours(1)));
        var address = WorksSharedDocumentClient.GetLinkAddress(origin, link);
        var review = await new WorksSharedDocumentClient(ownerHttp).OpenAsync(address);
        var anonymous = await new WorksSharedDocumentClient(anonymousHttp).OpenAsync(address);
        var foreign = await new WorksSharedDocumentClient(foreignHttp).OpenAsync(address);
        var paragraph = await review.ReadReviewAsync();
        var comment = await review.PostReviewAsync(new(paragraph.Revision, Guid.NewGuid(), paragraph.Target!.Id, Body, Quote: "Thursday"));
        var page = await review.ReadReviewAsync();
        var suggested = await review.ListReviewRecipientsAsync();
        var due = new DateOnly(2030, 6, 15);
        var assignment = new RemoteReviewTaskAssignment(page.Revision, Guid.NewGuid(),
            new(page.Position, page.Target!.Id, page.Messages.Single().ThreadId, page.Target.Cell, page.Offset),
            member, "Confirm launch date", due);
        Require(page.CanAssignTasks && suggested is { Self.Name: "Inbox owner", Recipients: [{ Name: "Inbox member" }] },
            "Registered participants could not discover assignment recipients including themselves.");
        Require(!(await anonymous.ReadReviewAsync()).CanAssignTasks && !(await foreign.ReadReviewAsync()).CanAssignTasks,
            "Public review exposed task assignment to an anonymous or foreign reviewer.");
        await Denied("SHARE_PERMISSION_DENIED", () => anonymous.AssignReviewTaskAsync(assignment));
        await Denied("SHARE_PERMISSION_DENIED", () => foreign.AssignReviewTaskAsync(assignment));
        await Denied("AUTH_REQUIRED", () => new WorksReviewTaskClient(anonymousHttp).GetAsync());
        await Denied("REVIEW_TASK_SOURCE_UPDATED", () => review.AssignReviewTaskAsync(assignment with
        { Anchor = assignment.Anchor with { ThreadId = Guid.NewGuid() } }));
        await Denied("REVIEW_RECIPIENT_UNAVAILABLE", () => review.AssignReviewTaskAsync(assignment with { AssigneeId = Guid.NewGuid() }));

        var concurrent = await Task.WhenAll(review.AssignReviewTaskAsync(assignment), review.AssignReviewTaskAsync(assignment));
        var task = concurrent[0];
        Require(task.Id == concurrent[1].Id && task.DocumentId == word.Id && task.Due == due &&
            task.Source.Revision == comment.Revision && task.Source.Anchor == assignment.Anchor && task.Source.Excerpt == Body &&
            task.IsCreatedByMe && !task.IsAssignedToMe && task.Version == 0,
            "Retrying assignment did not return one task tied to the original review.");
        await Denied("IDEMPOTENCY_CONFLICT", () => review.AssignReviewTaskAsync(assignment with { Title = "Different task title" }));
        var memberPage = await receiver.GetAsync(RemoteReviewTaskScope.AssignedToMe, completed: false, reveal: task.Id);
        Require(memberPage.Tasks.Single(item => item.Id == task.Id) is { IsAssignedToMe: true, IsCreatedByMe: false } &&
            (await receiver.GetAsync(RemoteReviewTaskScope.CreatedByMe)).Tasks.All(item => item.Id != task.Id) &&
            (await creator.GetAsync(RemoteReviewTaskScope.CreatedByMe)).Tasks.Any(item => item.Id == task.Id),
            "The task did not appear only in its appropriate scopes.");
        Require((await new WorksReviewTaskClient(foreignHttp).GetAsync(reveal: task.Id)).Tasks.IsEmpty,
            "Revealing a task crossed the tenant boundary.");
        Require((await review.ReadReviewAsync()) is { Revision: var current, Messages: [{ OpenTasks: 1 }] } && current == comment.Revision &&
            (await anonymous.ReadReviewAsync()).Messages.Single().OpenTasks == 0,
            "Assignment changed the document revision or exposed private task metadata.");
        RemoteInboxItem notification = (await inbox.GetAsync()).Items.Single(item => item.ReviewTaskId == task.Id);
        Require(notification is { Kind: RemoteInboxEventKind.ReviewTaskAssigned, IsRead: false } && notification.Revision == comment.Revision,
            "Concurrent assignment failed to produce one correctly linked inbox notification.");
        await inbox.MarkReadAsync(new(Ids: [notification.Id]));

        var done = await receiver.SetStateAsync(word.Id, task.Id, new(0, true));
        var again = await receiver.SetStateAsync(word.Id, task.Id, new(0, true));
        Require(done is { IsCompleted: true, Version: 1 } && again.Version == done.Version &&
            (await receiver.GetAsync(completed: false)).Tasks.All(item => item.Id != task.Id),
            "Completing the task was not idempotent or did not update the open view.");
        await Denied("REVIEW_TASK_CONFLICT", () => creator.SetStateAsync(word.Id, task.Id, new(0, false)));
        var reopened = await creator.SetStateAsync(word.Id, task.Id, new(done.Version, false));
        Require(!reopened.IsCompleted && reopened.Version == 2 && (await review.ReadReviewAsync()).Messages.Single().OpenTasks == 1,
            "Reopening did not restore the original task or its thread indicator.");

        var settings = await inbox.GetAsync();
        await inbox.SetPreferencesAsync(new(settings.PreferencesVersion, settings.Preferences with { ReviewTasks = false }));
        var quiet = await review.AssignReviewTaskAsync(assignment with { IdempotencyKey = Guid.NewGuid(), Title = "Silent assignment" });
        var self = await review.AssignReviewTaskAsync(assignment with { IdempotencyKey = Guid.NewGuid(), AssigneeId = suggested.Self!.SubjectId });
        Require((await receiver.GetAsync()).Tasks.Any(item => item.Id == quiet.Id) &&
            (await inbox.GetAsync()).Items.All(item => item.ReviewTaskId != quiet.Id) &&
            self.IsAssignedToMe && self.IsCreatedByMe && (await new WorksInboxClient(ownerHttp).GetAsync()).Items.All(item => item.ReviewTaskId != self.Id),
            "Opting out blocked tasks, or self-assignment delivered an inbox notification.");

        using var history = new MemoryStream();
        await new WorksDocumentClient(memberHttp).DownloadAsync(word.Id, history, comment.Revision);
        history.Position = 0;
        await using var document = await WorksSdk.OpenAsync(history, new("review.jwork"));
        var text = (TextDocument)document.GetSnapshot().Document;
        var removed = await owner.ApplyCommandsAsync(word.Id, new(comment.Revision, Guid.NewGuid(),
            [new ReplaceParagraphs(text.Paragraphs.RemoveAt(0))]));
        await Denied("REVISION_CONFLICT", () => review.AssignReviewTaskAsync(assignment with { IdempotencyKey = Guid.NewGuid() }));
        var currentPage = await review.ReadReviewAsync();
        Require(currentPage.Revision == removed.Revision && currentPage.Messages.IsEmpty &&
            (await review.AssignReviewTaskAsync(assignment)).Id == task.Id,
            "After deleting the anchor, a stale assignment attached to a new paragraph or its valid receipt could not be replayed.");
        var closed = await receiver.SetStateAsync(word.Id, task.Id, new(reopened.Version, true));
        Require(closed.IsCompleted && closed.Version == 3 && closed.Source == task.Source &&
            (await receiver.GetAsync(completed: true)).Tasks.Any(item => item.Id == task.Id && item.Source == task.Source),
            "Source context was not retained when commenting moved on or the task was completed.");

        using var revokeInput = new MemoryStream(Encoding.UTF8.GetBytes("Revocation task fixture."));
        var revoked = await owner.ImportAsync(revokeInput, "Private task.txt", Guid.NewGuid());
        await owner.ShareAsync(revoked.Id, new(member, RemoteDocumentRole.Reader));
        var revokeLink = await owner.CreateLinkAsync(revoked.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, DateTimeOffset.UtcNow.AddHours(1)));
        var revokeReview = await new WorksSharedDocumentClient(ownerHttp).OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, revokeLink));
        var revokePage = await revokeReview.ReadReviewAsync();
        await revokeReview.PostReviewAsync(new(revokePage.Revision, Guid.NewGuid(), revokePage.Target!.Id, "Review access."));
        revokePage = await revokeReview.ReadReviewAsync();
        var inaccessible = await revokeReview.AssignReviewTaskAsync(new(revokePage.Revision, Guid.NewGuid(),
            new(revokePage.Position, revokePage.Target!.Id, revokePage.Messages.Single().ThreadId), member, "Review access"));
        await owner.RevokeAsync(revoked.Id, member);
        Require((await receiver.GetAsync(reveal: inaccessible.Id)).Tasks.All(item => item.Id != inaccessible.Id),
            "A task with revoked document access remained visible.");
        await Denied("DOCUMENT_NOT_FOUND", () => receiver.SetStateAsync(revoked.Id, inaccessible.Id, new(0, true)));

        await File.WriteAllLinesAsync(Path.Combine(proofDirectory, ProofFile), [task.Id.ToString("D"), word.Id.ToString("D")]);
        Console.WriteLine("WORKS_REVIEW_TASKS_OK");
    }

    internal static async Task VerifyRestartAsync(HttpClient memberHttp, string proofDirectory)
    {
        var ids = await File.ReadAllLinesAsync(Path.Combine(proofDirectory, ProofFile));
        var taskId = Guid.Parse(ids[0]);
        var page = await new WorksReviewTaskClient(memberHttp).GetAsync(reveal: taskId);
        Require(page.Tasks.Single(task => task.Id == taskId) is { IsCompleted: true, Version: 3, Source.Excerpt: Body } item &&
            item.DocumentId == Guid.Parse(ids[1]), "Restart lost task state or the frozen source context.");
        var inbox = await new WorksInboxClient(memberHttp).GetAsync();
        Require(!inbox.Preferences.ReviewTasks && inbox.Items.Single(notice => notice.ReviewTaskId == taskId).IsRead,
            "Restart lost the task notification preference or read receipt.");
        Console.WriteLine("WORKS_REVIEW_TASKS_RESTART_OK");
    }
}
