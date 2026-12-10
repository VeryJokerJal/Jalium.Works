using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class ApprovalProof
{
    private const string ProofFile = "approval-restart.txt";
    private const string FinalNote = "Release checklist verified.";
    private const string ReturnNote = "Please attach the accessibility checklist.";

    internal static async Task VerifyAsync(HttpClient ownerHttp, HttpClient memberHttp, HttpClient approverHttp,
        HttpClient foreignHttp, HttpClient anonymousHttp, string proofDirectory)
    {
        var member = Guid.Parse(Environment.GetEnvironmentVariable("WORKS_LINK_MEMBER_ID")!);
        var approver = Guid.Parse(Environment.GetEnvironmentVariable("WORKS_LINK_APPROVER_ID")!);
        var ownerId = Guid.Parse(Environment.GetEnvironmentVariable("WORKS_LINK_OWNER_ID")!);
        var documents = new WorksDocumentClient(ownerHttp);
        var creator = new WorksApprovalClient(ownerHttp);
        var first = new WorksApprovalClient(memberHttp);
        var second = new WorksApprovalClient(approverHttp);
        var memberInbox = new WorksInboxClient(memberHttp);
        var approverInbox = new WorksInboxClient(approverHttp);
        var ownerInbox = new WorksInboxClient(ownerHttp);

        using var input = new MemoryStream(Encoding.UTF8.GetBytes("Launch checklist and budget summary."));
        var document = await documents.ImportAsync(input, "Release approval.txt", Guid.NewGuid());
        var source = document.CurrentVersion;
        await documents.ShareAsync(document.Id, new(member, RemoteDocumentRole.Reader));
        await documents.ShareAsync(document.Id, new(approver, RemoteDocumentRole.Editor));
        var original = await creator.GetAsync(document.Id);
        Require(original.CanSubmit && original.Current.Revision == source.Revision && original.Approvals.IsEmpty &&
            original.EligibleReviewers.Select(person => person.SubjectId).ToHashSet().SetEquals([member, approver]),
            "The approval board failed to identify the current revision and eligible direct accounts.");
        Require(!(await first.GetAsync(document.Id)).CanSubmit, "A direct reader was offered submission rights.");

        var submission = new RemoteApprovalSubmission(source.Revision, Guid.NewGuid(), [member, approver], "Release approval");
        await Denied("AUTH_REQUIRED", () => new WorksApprovalClient(anonymousHttp).GetAsync(document.Id));
        await Denied("DOCUMENT_NOT_FOUND", () => new WorksApprovalClient(foreignHttp).GetAsync(document.Id));
        await Denied("PERMISSION_DENIED", () => first.SubmitAsync(document.Id, submission with { Approvers = [ownerId] }));
        await Denied("INVALID_ARGUMENT", () => creator.SubmitAsync(document.Id, submission with { Approvers = [member, member] }));
        await Denied("INVALID_ARGUMENT", () => creator.SubmitAsync(document.Id, submission with { Approvers = [ownerId] }));
        await Denied("APPROVAL_RECIPIENT_UNAVAILABLE", () => creator.SubmitAsync(document.Id, submission with { Approvers = [Guid.NewGuid()] }));

        var submissions = await Task.WhenAll(creator.SubmitAsync(document.Id, submission), creator.SubmitAsync(document.Id, submission));
        var approval = submissions[0];
        Require(submissions[1].Id == approval.Id && approval.IsCurrent && approval.Revision == source.Revision &&
            approval.Sha256 == source.Sha256 && approval.Status == RemoteApprovalStatus.Pending && approval.CanWithdraw &&
            !approval.CanDecide && approval.Stages is [{ Reviewer: "Inbox member" }, { Reviewer: "Second approver" }],
            "Concurrent submission changed the frozen content or did not retain the ordered reviewers.");
        await Denied("IDEMPOTENCY_CONFLICT", () => creator.SubmitAsync(document.Id, submission with { Title = "Different approval" }));
        await Denied("APPROVAL_EXISTS", () => creator.SubmitAsync(document.Id, submission with { IdempotencyKey = Guid.NewGuid() }));
        Require((await At(first, approval.Id)).CanDecide && !(await At(second, approval.Id)).CanDecide,
            "The gated decision step was available to the wrong reviewer.");

        var notice = (await Notices(memberInbox, approval.Id)).Single();
        Require(notice.Kind == RemoteInboxEventKind.ApprovalRequested && notice.Revision == source.Revision && !notice.IsRead &&
            (await Notices(approverInbox, approval.Id)).Length == 0, "Submission did not notify only the active reviewer.");
        await memberInbox.MarkReadAsync(new(Ids: [notice.Id]));

        var firstRequest = new RemoteApprovalDecision(approval.Version, Guid.NewGuid(), RemoteApprovalAction.Approve, "Scope checked.");
        await Denied("APPROVAL_NOT_ALLOWED", () => second.DecideAsync(document.Id, approval.Id, firstRequest));
        await Denied("APPROVAL_NOT_ALLOWED", () => creator.DecideAsync(document.Id, approval.Id, firstRequest));
        var decisions = await Task.WhenAll(first.DecideAsync(document.Id, approval.Id, firstRequest),
            first.DecideAsync(document.Id, approval.Id, firstRequest));
        var advanced = decisions[0];
        Require(advanced.Version == approval.Version + 1 && decisions[1].Version == advanced.Version &&
            advanced.Status == RemoteApprovalStatus.Pending &&
            advanced.Stages is [{ Decision: RemoteApprovalAction.Approve, Note: "Scope checked.", DecidedAt: not null }, { Decision: null }] &&
            !(await At(first, approval.Id)).CanDecide && (await At(second, approval.Id)).CanDecide &&
            (await Notices(approverInbox, approval.Id)).Single().Kind == RemoteInboxEventKind.ApprovalRequested,
            "A successful stage or its retry failed to advance exactly once to the next approver.");
        await Denied("APPROVAL_CONFLICT", () => second.DecideAsync(document.Id, approval.Id, firstRequest with { IdempotencyKey = Guid.NewGuid() }));
        await Denied("IDEMPOTENCY_CONFLICT", () => first.DecideAsync(document.Id, approval.Id, firstRequest with { Note = "Different decision" }));

        var finalRequest = new RemoteApprovalDecision(advanced.Version, Guid.NewGuid(), RemoteApprovalAction.Approve, FinalNote);
        var certified = await second.DecideAsync(document.Id, approval.Id, finalRequest);
        var replay = await second.DecideAsync(document.Id, approval.Id, finalRequest);
        Require(certified.Status == RemoteApprovalStatus.Approved && certified.IsCurrent && certified.Version == advanced.Version + 1 &&
            replay.Version == certified.Version && (await first.DecideAsync(document.Id, approval.Id, firstRequest)).Id == approval.Id &&
            (await creator.GetAsync(document.Id)).Current.Sha256 == source.Sha256 &&
            (await Notices(ownerInbox, approval.Id)).Single().Kind == RemoteInboxEventKind.ApprovalDecided &&
            (await Notices(memberInbox, approval.Id)).Single().IsRead,
            "Approval or replay did not retain the final result and one linked outcome notification.");
        await Denied("APPROVAL_EXISTS", () => creator.SubmitAsync(document.Id, submission with { IdempotencyKey = Guid.NewGuid() }));

        using var frozen = new MemoryStream();
        await new WorksDocumentClient(memberHttp).DownloadAsync(document.Id, frozen, certified.Revision);
        Require(string.Equals(Convert.ToHexString(SHA256.HashData(frozen.ToArray())), certified.Sha256, StringComparison.OrdinalIgnoreCase),
            "The approved historical artifact did not match the frozen hash.");
        var edited = await documents.ApplyCommandsAsync(document.Id, new(source.Revision, Guid.NewGuid(), [new SetPageSetup(new PageSetup(500, 700))]));
        var historical = await At(creator, approval.Id);
        Require(historical is { IsCurrent: false, Status: RemoteApprovalStatus.Approved } && historical.Sha256 == source.Sha256 &&
            historical.Revision == source.Revision, "A document edit moved the approval to a new revision or lost its old result.");

        var next = submission with { BaseRevision = edited.Revision, IdempotencyKey = Guid.NewGuid(), Title = "Updated release approval" };
        var pending = await creator.SubmitAsync(document.Id, next);
        await documents.RevokeAsync(document.Id, approver);
        await Denied("DOCUMENT_NOT_FOUND", () => second.GetAsync(document.Id));
        await Denied("APPROVAL_RECIPIENT_UNAVAILABLE", () => first.DecideAsync(document.Id, pending.Id,
            new(pending.Version, Guid.NewGuid(), RemoteApprovalAction.Approve)));
        var unaffected = await At(creator, pending.Id);
        Require(unaffected.Version == pending.Version && unaffected.Stages.All(stage => stage.Decision is null) &&
            (await Notices(approverInbox, approval.Id)).Length == 0, "Revocation lost atomicity or disclosed a prior approval notice.");

        var changed = await documents.ApplyCommandsAsync(document.Id, new(edited.Revision, Guid.NewGuid(), [new SetPageSetup(new PageSetup(510, 710))]));
        var stale = await At(first, pending.Id);
        Require(stale is { Status: RemoteApprovalStatus.Superseded, IsCurrent: false, CanDecide: false, CanWithdraw: false } &&
            stale.Sha256 == edited.Sha256 && stale.Revision == edited.Revision, "An outdated pending approval remained actionable.");
        await Denied("REVISION_CONFLICT", () => first.DecideAsync(document.Id, pending.Id,
            new(pending.Version, Guid.NewGuid(), RemoteApprovalAction.Approve)));
        await Denied("REVISION_CONFLICT", () => creator.SubmitAsync(document.Id, next with { IdempotencyKey = Guid.NewGuid() }));

        var restored = await documents.RestoreAsync(document.Id, new(changed.Revision, source.Revision, Guid.NewGuid()));
        var board = await creator.GetAsync(document.Id);
        Require(restored.Sha256 == source.Sha256 && restored.Revision > source.Revision && board.Current.Revision == restored.Revision &&
            board.Approvals.All(item => !item.IsCurrent && item.Revision != restored.Revision),
            "Restoring identical bytes incorrectly reactivated an older approval.");
        await documents.ShareAsync(document.Id, new(approver, RemoteDocumentRole.Editor));

        var byEditor = await second.SubmitAsync(document.Id, new(restored.Revision, Guid.NewGuid(), [ownerId], "Editor request"));
        Require((await At(creator, byEditor.Id)).CanDecide && (await first.GetAsync(document.Id)).Approvals.All(item => item.Id != byEditor.Id),
            "An editor could not submit to the owner, or an unrelated direct reader saw the workflow.");
        await Denied("APPROVAL_NOT_FOUND", () => first.DecideAsync(document.Id, byEditor.Id,
            new(byEditor.Version, Guid.NewGuid(), RemoteApprovalAction.Approve)));
        var withdrawal = new RemoteApprovalDecision(byEditor.Version, Guid.NewGuid(), RemoteApprovalAction.Withdraw, "Preparing a new submission.");
        var withdrawn = await second.DecideAsync(document.Id, byEditor.Id, withdrawal);
        Require(withdrawn.Status == RemoteApprovalStatus.Withdrawn && withdrawn.OutcomeNote == "Preparing a new submission." &&
            withdrawn.Stages is [{ Decision: null }], "Withdrawal fabricated a reviewer decision or lost its reason.");
        var withdrawalReplay = await second.DecideAsync(document.Id, byEditor.Id, withdrawal);
        var withdrawalNotices = await Notices(ownerInbox, byEditor.Id);
        Require(withdrawalReplay.Version == withdrawn.Version && withdrawalNotices.Length == 2 &&
            withdrawalNotices.Count(item => item.Kind == RemoteInboxEventKind.ApprovalRequested) == 1 &&
            withdrawalNotices.Count(item => item.Kind == RemoteInboxEventKind.ApprovalDecided) == 1 &&
            withdrawalNotices.All(item => item.Revision == restored.Revision),
            "Withdrawal or replay failed to notify the active reviewer exactly once about the same revision.");

        var settings = await memberInbox.GetAsync();
        Require(settings.Preferences.Approvals, "An old inbox profile defaulted to unsubscribed from approval notices.");
        await memberInbox.SetPreferencesAsync(new(settings.PreferencesVersion, settings.Preferences with { Approvals = false }));
        var sentBack = await creator.SubmitAsync(document.Id,
            new(restored.Revision, Guid.NewGuid(), [member], "Approval with missing checklist"));
        Require((await At(first, sentBack.Id)).CanDecide && (await Notices(memberInbox, sentBack.Id)).Length == 0,
            "Opting out of approval notifications hid the request or still delivered its notice.");
        var proposedReturn = new RemoteApprovalDecision(sentBack.Version, Guid.NewGuid(), RemoteApprovalAction.Return);
        await Denied("INVALID_ARGUMENT", () => first.DecideAsync(document.Id, sentBack.Id, proposedReturn));
        var returned = await first.DecideAsync(document.Id, sentBack.Id, proposedReturn with { Note = ReturnNote });
        Require(returned.Status == RemoteApprovalStatus.Returned && returned.OutcomeNote == ReturnNote &&
            returned.Stages is [{ Decision: RemoteApprovalAction.Return, Note: ReturnNote, DecidedAt: not null }] &&
            (await Notices(ownerInbox, returned.Id)).Single().Kind == RemoteInboxEventKind.ApprovalDecided,
            "Returning the approval lost its reason or failed to deliver the result.");

        await File.WriteAllLinesAsync(Path.Combine(proofDirectory, ProofFile),
            [document.Id.ToString("D"), approval.Id.ToString("D"), returned.Id.ToString("D"), withdrawn.Id.ToString("D"), source.Sha256]);
        Console.WriteLine("WORKS_APPROVALS_OK");

        async Task<RemoteApproval> At(WorksApprovalClient client, Guid id) =>
            (await client.GetAsync(document.Id)).Approvals.Single(item => item.Id == id);
        async Task<RemoteInboxItem[]> Notices(WorksInboxClient client, Guid id) =>
            (await client.GetAsync()).Items.Where(item => item.DocumentId == document.Id && item.ApprovalId == id).ToArray();
    }

    internal static async Task VerifyRestartAsync(HttpClient ownerHttp, HttpClient memberHttp, string proofDirectory)
    {
        var checkpoint = await File.ReadAllLinesAsync(Path.Combine(proofDirectory, ProofFile));
        var documentId = Guid.Parse(checkpoint[0]);
        var approvalId = Guid.Parse(checkpoint[1]);
        var owner = await new WorksApprovalClient(ownerHttp).GetAsync(documentId);
        var approved = owner.Approvals.Single(item => item.Id == approvalId);
        Require(approved is { IsCurrent: false, Status: RemoteApprovalStatus.Approved, ClosedBy: "Second approver", ClosedAt: not null,
                Stages: [{ Decision: RemoteApprovalAction.Approve }, { Decision: RemoteApprovalAction.Approve, Note: FinalNote }] } &&
            approved.Sha256 == checkpoint[4] && owner.Current.Sha256 == approved.Sha256 && owner.Current.Revision > approved.Revision,
            "Restart lost the ordered record or reactivated a historical approval at the restored content.");
        Require(owner.Approvals.Single(item => item.Id == Guid.Parse(checkpoint[2]))
                is { Status: RemoteApprovalStatus.Returned, OutcomeNote: ReturnNote } &&
            owner.Approvals.Single(item => item.Id == Guid.Parse(checkpoint[3])).Status == RemoteApprovalStatus.Withdrawn,
            "Restart lost returned or withdrawn results.");
        var settings = await new WorksInboxClient(memberHttp).GetAsync();
        Require(!settings.Preferences.Approvals && settings.Items.Single(item => item.ApprovalId == approvalId).IsRead,
            "Restart lost the approval notification preference or read receipt.");
        Console.WriteLine("WORKS_APPROVALS_RESTART_OK");
    }
}
