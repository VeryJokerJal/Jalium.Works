using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record ArchiveApproval(Guid Id, long Revision, string Sha256, Guid Requester, string Signature,
    string Title, DateTimeOffset CreatedAt, ImmutableArray<Guid> Approvers, ImmutableArray<ArchiveApprovalDecision> Decisions);

internal sealed record ArchiveApprovalDecision(Guid IdempotencyKey, string Signature, Guid Actor, RemoteApprovalAction Action,
    string? Note, DateTimeOffset DecidedAt);

internal sealed partial class DocumentArchive
{
    private const int MaximumApprovalsPerDocument = 256;

    internal Task<RemoteApprovalBoard> ReadApprovalsAsync(ServicePrincipal caller, Guid documentId, CancellationToken token) =>
        Locked(async () =>
        {
            var (record, role) = await Authorize(caller, documentId, RemoteDocumentRole.Reader, token);
            ImmutableArray<RemoteReviewRecipient> eligible = role is RemoteDocumentRole.Reader ? [] :
            [
                .. record.Shares.Keys.Append(record.Owner)
                    .Where(subject => subject != caller.SubjectId && HasDocumentAccountAccess(record, subject))
                    .Select(subject => new RemoteReviewRecipient(subject, InboxDisplayName(record.Tenant, subject)))
                    .OrderBy(person => person.Name, StringComparer.Ordinal).ThenBy(person => person.SubjectId)
            ];
            return new RemoteApprovalBoard(record.Current,
                [.. record.Approvals.Reverse().Where(approval => VisibleApproval(record, approval, caller.SubjectId))
                    .Select(approval => DescribeApproval(record, approval, caller.SubjectId))],
                eligible, !eligible.IsEmpty && record.Approvals.Length < MaximumApprovalsPerDocument && !HasCurrentApproval(record));
        }, token);

    internal Task<RemoteApproval> SubmitApprovalAsync(ServicePrincipal caller, Guid documentId, RemoteApprovalSubmission request,
        CancellationToken token) => Locked(async () =>
    {
        if (request.BaseRevision < 0 || request.IdempotencyKey == Guid.Empty ||
            !ValidApprovalTitle(request.Title) || !ValidApprovalApprovers(request.Approvers, caller.SubjectId))
            throw Invalid("请检查审批标题、文档修订和审批人。");

        var (record, _) = await Authorize(caller, documentId, RemoteDocumentRole.Editor, token);
        string signature = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(request, WorksProtocolJson.Default.RemoteApprovalSubmission)));
        Guid id = new(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"approval/{caller.TenantId:N}/{record.Id:N}/{caller.SubjectId:N}/{request.IdempotencyKey:N}")).AsSpan(0, 16));
        if (record.Approvals.FirstOrDefault(item => item.Id == id) is { } replay)
        {
            if (replay.Requester != caller.SubjectId || replay.Signature != signature) throw Conflict();
            return DescribeApproval(record, replay, caller.SubjectId);
        }

        RequireRevision(record, request.BaseRevision);
        if (HasCurrentApproval(record))
            throw Error(409, "APPROVAL_EXISTS", "此修订已有进行中或已通过的审批。", "查看当前修订的审批记录。", true);
        if (record.Approvals.Length >= MaximumApprovalsPerDocument) throw Limit("此文档已达到审批记录数量上限。");
        if (request.Approvers.Any(subject => !HasDocumentAccountAccess(record, subject))) throw ApprovalRecipientUnavailable();

        var approval = new ArchiveApproval(id, record.Current.Revision, record.Current.Sha256, caller.SubjectId, signature,
            request.Title.Trim(), DateTimeOffset.UtcNow, request.Approvers, []);
        var updated = await RecordApprovalNoticeAsync(record with { Approvals = record.Approvals.Add(approval) },
            approval.Id, caller.SubjectId, approval.Approvers[0], approval.Revision, RemoteInboxEventKind.ApprovalRequested, token);
        await Commit(updated, null, token);
        return DescribeApproval(updated, approval, caller.SubjectId);
    }, token);

    internal Task<RemoteApproval> DecideApprovalAsync(ServicePrincipal caller, Guid documentId, Guid approvalId,
        RemoteApprovalDecision request, CancellationToken token) => Locked(async () =>
    {
        if (approvalId == Guid.Empty || request.BaseVersion < 0 || request.IdempotencyKey == Guid.Empty ||
            request.Action is not (RemoteApprovalAction.Approve or RemoteApprovalAction.Return or RemoteApprovalAction.Withdraw) ||
            !ValidApprovalNote(request.Action, request.Note))
            throw Invalid("请检查审批操作、记录版本及说明。退回时需要填写原因。");

        var (record, _) = await Authorize(caller, documentId, RemoteDocumentRole.Reader, token);
        var approval = record.Approvals.FirstOrDefault(item => item.Id == approvalId);
        if (approval is null || !VisibleApproval(record, approval, caller.SubjectId))
            throw Error(404, "APPROVAL_NOT_FOUND", "找不到该审批记录。", "检查审批和文档访问权限。");

        string signature = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(request, WorksProtocolJson.Default.RemoteApprovalDecision)));
        if (approval.Decisions.FirstOrDefault(item => item.IdempotencyKey == request.IdempotencyKey) is { } replay)
        {
            if (replay.Actor != caller.SubjectId || replay.Signature != signature) throw Conflict();
            return DescribeApproval(record, approval, caller.SubjectId);
        }

        if (request.BaseVersion != approval.Decisions.Length)
            throw Error(409, "APPROVAL_CONFLICT", "审批状态已有更新。", "刷新审批记录后重新操作。", true);
        if (StoredApprovalStatus(approval) != RemoteApprovalStatus.Pending)
            throw Error(409, "APPROVAL_CLOSED", "此审批已结束。", "查看已记录的审批结果。", true);
        RequireRevision(record, approval.Revision);

        int stage = approval.Decisions.Length;
        if (request.Action == RemoteApprovalAction.Withdraw ?
                !CanWithdrawApproval(record, approval, caller.SubjectId) : approval.Approvers[stage] != caller.SubjectId)
            throw Error(403, "APPROVAL_NOT_ALLOWED", "当前账户无法执行此审批操作。", "由当前审批人处理，或由发起人和文件所有者撤回。");

        bool advance = request.Action == RemoteApprovalAction.Approve && stage + 1 < approval.Approvers.Length;
        if (advance && !HasDocumentAccountAccess(record, approval.Approvers[stage + 1])) throw ApprovalRecipientUnavailable();

        var decision = new ArchiveApprovalDecision(request.IdempotencyKey, signature, caller.SubjectId, request.Action,
            string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(), DateTimeOffset.UtcNow);
        var changed = approval with { Decisions = approval.Decisions.Add(decision) };
        var updated = record with { Approvals = record.Approvals.Replace(approval, changed) };
        Guid recipient = advance ? approval.Approvers[stage + 1] : approval.Requester;
        var kind = advance ? RemoteInboxEventKind.ApprovalRequested : RemoteInboxEventKind.ApprovalDecided;
        updated = await RecordApprovalNoticeAsync(updated, approval.Id, caller.SubjectId, recipient, approval.Revision, kind, token);
        if (request.Action == RemoteApprovalAction.Withdraw)
        {
            updated = await RecordApprovalNoticeAsync(updated, approval.Id, caller.SubjectId, approval.Approvers[stage],
                approval.Revision, RemoteInboxEventKind.ApprovalDecided, token);
        }
        await Commit(updated, null, token);
        return DescribeApproval(updated, changed, caller.SubjectId);
    }, token);

    private static JobFailure ApprovalRecipientUnavailable() =>
        Error(409, "APPROVAL_RECIPIENT_UNAVAILABLE", "审批人已无法访问此文档。", "核对文档访问权和审批人。", true);

    private RemoteApproval DescribeApproval(ArchiveDocument record, ArchiveApproval approval, Guid subject)
    {
        var stored = StoredApprovalStatus(approval);
        bool current = approval.Revision == record.Current.Revision && approval.Sha256 == record.Current.Sha256;
        bool pending = stored == RemoteApprovalStatus.Pending;
        var status = pending && !current ? RemoteApprovalStatus.Superseded : stored;
        var stages = ImmutableArray.CreateBuilder<RemoteApprovalStage>(approval.Approvers.Length);
        for (int i = 0; i < approval.Approvers.Length; i++)
        {
            Guid reviewer = approval.Approvers[i];
            var decision = i < approval.Decisions.Length ? approval.Decisions[i] : null;
            if (decision?.Action == RemoteApprovalAction.Withdraw) decision = null;
            stages.Add(new(InboxDisplayName(record.Tenant, reviewer), reviewer == subject, decision?.Action, decision?.Note, decision?.DecidedAt));
        }

        var outcome = pending ? null : approval.Decisions[^1];
        return new RemoteApproval(approval.Id, approval.Revision, approval.Sha256, approval.Title,
            InboxDisplayName(record.Tenant, approval.Requester), approval.CreatedAt, approval.Decisions.Length,
            status, current, stages.MoveToImmutable(),
            pending && current && approval.Approvers[approval.Decisions.Length] == subject,
            pending && current && CanWithdrawApproval(record, approval, subject), outcome?.Note)
        {
            ClosedBy = outcome is not null ? InboxDisplayName(record.Tenant, outcome.Actor) : null,
            ClosedAt = outcome?.DecidedAt
        };
    }

    private static bool VisibleApproval(ArchiveDocument record, ArchiveApproval approval, Guid subject) =>
        CanWithdrawApproval(record, approval, subject) || approval.Approvers.Contains(subject);

    private static bool CanWithdrawApproval(ArchiveDocument record, ArchiveApproval approval, Guid subject) =>
        subject == record.Owner || subject == approval.Requester;

    private static bool HasCurrentApproval(ArchiveDocument record) => record.Approvals.Any(item =>
        item.Revision == record.Current.Revision && StoredApprovalStatus(item) is RemoteApprovalStatus.Pending or RemoteApprovalStatus.Approved);

    private static RemoteApprovalStatus StoredApprovalStatus(ArchiveApproval approval) => approval.Decisions.IsEmpty
        ? RemoteApprovalStatus.Pending
        : approval.Decisions[^1].Action switch
        {
            RemoteApprovalAction.Return => RemoteApprovalStatus.Returned,
            RemoteApprovalAction.Withdraw => RemoteApprovalStatus.Withdrawn,
            _ when approval.Decisions.Length == approval.Approvers.Length => RemoteApprovalStatus.Approved,
            _ => RemoteApprovalStatus.Pending
        };

    private static bool ValidApprovalTitle(string? title) =>
        title is { Length: > 0 and <= RemoteApprovalSubmission.MaximumTitleLength } &&
        !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl);

    private static bool ValidApprovalApprovers(ImmutableArray<Guid> reviewers, Guid requester) =>
        !reviewers.IsDefaultOrEmpty && reviewers.Length <= RemoteApprovalSubmission.MaximumApprovers &&
        !reviewers.Contains(Guid.Empty) && !reviewers.Contains(requester) && reviewers.Distinct().Count() == reviewers.Length;

    private static bool ValidApprovalNote(RemoteApprovalAction action, string? note) =>
        (action != RemoteApprovalAction.Return || !string.IsNullOrWhiteSpace(note)) &&
        (note is null || note.Length <= RemoteApprovalDecision.MaximumNoteLength &&
            !note.Any(character => char.IsControl(character) && character is not ('\t' or '\n' or '\r')));

    internal static bool ValidApprovals(ArchiveDocument record)
    {
        if (record.Approvals.IsDefault || record.Approvals.Length > MaximumApprovalsPerDocument) return false;
        var ids = new HashSet<Guid>();
        var activeRevisions = new HashSet<long>();
        foreach (var approval in record.Approvals)
        {
            if (approval is null || approval.Id == Guid.Empty || !ids.Add(approval.Id) || approval.Requester == Guid.Empty ||
                approval.Revision < 0 || approval.Revision >= record.Versions.Length ||
                record.Versions[(int)approval.Revision]?.Public is not { } version || version.Sha256 != approval.Sha256 ||
                !IsDigest(approval.Signature) || !ValidApprovalTitle(approval.Title) ||
                approval.CreatedAt == default || approval.CreatedAt.Offset != TimeSpan.Zero ||
                !ValidApprovalApprovers(approval.Approvers, approval.Requester) || !ValidApprovalDecisions(record, approval))
                return false;
            if ((StoredApprovalStatus(approval) is RemoteApprovalStatus.Pending or RemoteApprovalStatus.Approved) &&
                !activeRevisions.Add(approval.Revision)) return false;
        }
        return true;
    }

    private static bool ValidApprovalDecisions(ArchiveDocument record, ArchiveApproval approval)
    {
        if (approval.Decisions.IsDefault || approval.Decisions.Length > approval.Approvers.Length) return false;
        var keys = new HashSet<Guid>();
        for (int i = 0; i < approval.Decisions.Length; i++)
        {
            var decision = approval.Decisions[i];
            if (decision is null || decision.IdempotencyKey == Guid.Empty || !keys.Add(decision.IdempotencyKey) ||
                !IsDigest(decision.Signature) || decision.DecidedAt == default || decision.DecidedAt.Offset != TimeSpan.Zero ||
                !ValidApprovalNote(decision.Action, decision.Note)) return false;
            if (decision.Action == RemoteApprovalAction.Withdraw)
                return i == approval.Decisions.Length - 1 && CanWithdrawApproval(record, approval, decision.Actor);
            if (decision.Actor != approval.Approvers[i] ||
                decision.Action is not (RemoteApprovalAction.Approve or RemoteApprovalAction.Return)) return false;
            if (decision.Action == RemoteApprovalAction.Return) return i == approval.Decisions.Length - 1;
        }
        return true;
    }

    private static bool ValidApprovalInboxEvent(ArchiveDocument record, ArchiveInboxEvent entry)
    {
        if (entry.ApprovalId is not { } id || record.Approvals.FirstOrDefault(item => item.Id == id) is not { } approval ||
            approval.Revision != entry.Revision) return false;
        if (entry.Kind == RemoteInboxEventKind.ApprovalDecided)
        {
            var outcome = StoredApprovalStatus(approval);
            return outcome != RemoteApprovalStatus.Pending && entry.Sender == approval.Decisions[^1].Actor &&
                (entry.Recipient == approval.Requester || outcome == RemoteApprovalStatus.Withdrawn &&
                    entry.Recipient == approval.Approvers[approval.Decisions.Length - 1]);
        }
        int reviewer = approval.Approvers.IndexOf(entry.Recipient);
        return reviewer == 0 ? entry.Sender == approval.Requester :
            reviewer > 0 && approval.Decisions.Length >= reviewer &&
            approval.Decisions[reviewer - 1] is { Action: RemoteApprovalAction.Approve, Actor: var prior } && prior == entry.Sender;
    }
}
