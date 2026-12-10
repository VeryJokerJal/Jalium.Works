using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record ArchiveReviewTask(Guid Id, Guid Creator, Guid Assignee, string Signature, string Title, DateOnly? Due,
    RemoteReviewTaskSource Source, DateTimeOffset CreatedAt, long Version = 0, DateTimeOffset? CompletedAt = null);

internal sealed partial class DocumentArchive
{
    private const int MaximumTasksPerDocument = 256;
    private const int MaximumReviewContext = 256;

    internal async Task<RemoteReviewTask> AssignReviewTaskAsync(LinkTicket ticket, RemoteReviewTaskAssignment request,
        CancellationToken token)
    {
        if (request.BaseRevision < 0 || request.IdempotencyKey == Guid.Empty || request.AssigneeId == Guid.Empty ||
            request.Anchor is not { Position: > 0, Offset: >= 0 } anchor || anchor.TargetId == Guid.Empty ||
            anchor.ThreadId == Guid.Empty || anchor.Cell is { Length: > 24 } || !ValidReviewTitle(request.Title))
            throw Invalid("请检查批注位置、负责人和任务标题。");

        var caller = ticket.Principal;
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, WorksProtocolJson.Default.RemoteReviewTaskAssignment)));
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"review-task/{caller.TenantId:N}/{ticket.ResourceId:N}/{caller.SubjectId:N}/{request.IdempotencyKey:N}")).AsSpan(0, 16));
        var initial = await Locked(async () =>
        {
            var record = await RequireTaskReviewerAsync(ticket, token);
            if (ReplayReviewTask(record, id, digest) is { } replay)
                return (Record: record, Task: (RemoteReviewTask?)await DescribeTaskAsync(record, replay, caller, token));
            RequireRevision(record, request.BaseRevision);
            RequireTaskAssignee(record, request.AssigneeId);
            return (Record: record, Task: (RemoteReviewTask?)null);
        }, token);
        if (initial.Task is { } task) return task;

        var page = await LoadReviewPageAsync(initial.Record, anchor.Position, anchor.Cell, anchor.Offset, detached: false, token);
        var comment = page.Messages.FirstOrDefault(message => !message.IsReply && message.ThreadId == anchor.ThreadId);
        if (page.Target is not { } target || target.Id != anchor.TargetId || page.Position != anchor.Position ||
            page.Offset != anchor.Offset || !string.Equals(target.Cell, anchor.Cell, StringComparison.OrdinalIgnoreCase) || comment is null)
            throw Error(409, "REVIEW_TASK_SOURCE_UPDATED", "找不到原来的批注位置。", "刷新批注后重新选择线程。", true);

        var location = target.Cell is { } cell ? $"{target.Label} · {cell}" : target.Label;
        var source = new RemoteReviewTaskSource(page.Revision, anchor with { Cell = target.Cell },
            ReviewContext(location), ReviewContext(comment.Author), ReviewContext(comment.Body));
        return await Locked(async () =>
        {
            var record = await RequireTaskReviewerAsync(ticket, token);
            if (ReplayReviewTask(record, id, digest) is { } replay) return await DescribeTaskAsync(record, replay, caller, token);
            RequireRevision(record, request.BaseRevision);
            RequireTaskAssignee(record, request.AssigneeId);
            if (record.ReviewTasks.Length >= MaximumTasksPerDocument) throw Limit("该文档已达到审阅任务数量上限。");
            var created = new ArchiveReviewTask(id, caller.SubjectId, request.AssigneeId, digest, request.Title.Trim(), request.Due,
                source, DateTimeOffset.UtcNow);
            var updated = record with { ReviewTasks = record.ReviewTasks.Add(created) };
            if (created.Assignee != created.Creator)
            {
                var account = await ReadInboxAccountAsync(new(record.Tenant, created.Assignee), token);
                if (account.Preferences.ReviewTasks)
                    updated = AddInboxEvents(updated, [new(created.Id, created.Assignee, created.Creator,
                        RemoteInboxEventKind.ReviewTaskAssigned, created.Source.Revision, created.CreatedAt)]);
            }
            await Commit(updated, null, token);
            return await DescribeTaskAsync(updated, created, caller, token);
        }, token);
    }

    internal Task<RemoteReviewTaskList> ListReviewTasksAsync(ServicePrincipal caller, RemoteReviewTaskScope scope, bool? completed,
        int offset, Guid? reveal, CancellationToken token) => Locked(async () =>
    {
        if (!Enum.IsDefined(scope) || offset < 0 || reveal == Guid.Empty) throw Invalid("请检查审阅任务筛选。");
        var catalog = await ReadFileCatalogAsync(caller.TenantId, token);
        var space = await ReadFileSpaceAsync(caller.TenantId, token);
        var tasks = (from document in catalog
                     where RoleFor(document, caller) is not null && !space.IsTrashed(document.Id)
                     from task in document.ReviewTasks
                     where VisibleReviewTask(document, task, caller.SubjectId) &&
                         (completed is null || completed == task.CompletedAt.HasValue) &&
                         (scope != RemoteReviewTaskScope.AssignedToMe || task.Assignee == caller.SubjectId) &&
                         (scope != RemoteReviewTaskScope.CreatedByMe || task.Creator == caller.SubjectId)
                     orderby task.CompletedAt.HasValue, task.Due is null, task.Due, task.CreatedAt descending, task.Id
                     select (document, task)).ToArray();
        if (reveal is { } id)
        {
            int index = Array.FindIndex(tasks, pair => pair.task.Id == id);
            if (index >= 0) offset = index;
        }
        int pageSize = RemoteReviewTaskList.PageSize;
        int first = tasks.Length == 0 ? 0 : Math.Min(offset, tasks.Length - 1) / pageSize * pageSize;
        return new RemoteReviewTaskList([.. tasks.Skip(first).Take(pageSize)
            .Select(pair => DescribeReviewTask(pair.document, pair.task, caller, space))], tasks.Length, first);
    }, token);

    internal Task<RemoteReviewTask> SetReviewTaskStateAsync(ServicePrincipal caller, Guid documentId, Guid taskId,
        RemoteReviewTaskState request, CancellationToken token) => Locked(async () =>
    {
        if (request.BaseVersion < 0 || taskId == Guid.Empty) throw Invalid("请检查审阅任务版本。");
        var (record, _) = await Authorize(caller, documentId, RemoteDocumentRole.Reader, token);
        var task = record.ReviewTasks.FirstOrDefault(item => item.Id == taskId);
        if (task is null || !VisibleReviewTask(record, task, caller.SubjectId))
            throw Error(404, "REVIEW_TASK_NOT_FOUND", "找不到该审阅任务。", "检查任务与文档访问权限。");
        if (task.CompletedAt.HasValue == request.Completed) return await DescribeTaskAsync(record, task, caller, token);
        if (task.Version != request.BaseVersion)
            throw Error(409, "REVIEW_TASK_CONFLICT", "任务状态已有更新。", "刷新任务列表后重新操作。", true);
        var updated = task with { Version = task.Version + 1, CompletedAt = request.Completed ? DateTimeOffset.UtcNow : null };
        await Commit(record with { ReviewTasks = record.ReviewTasks.Replace(task, updated) }, null, token);
        return await DescribeTaskAsync(record, updated, caller, token);
    }, token);

    private async Task<ArchiveDocument> RequireTaskReviewerAsync(LinkTicket ticket, CancellationToken token)
    {
        var (record, _) = await RequireReviewer(ticket, false, token);
        if (!CanMentionInReview(record, ticket)) throw LinkForbidden("分派审阅任务需要该文档的账户访问权。");
        return record;
    }

    private void RequireTaskAssignee(ArchiveDocument record, Guid assignee)
    {
        if (!HasDocumentAccountAccess(record, assignee))
            throw Error(409, "REVIEW_RECIPIENT_UNAVAILABLE", "负责人已无法访问此文档。", "刷新协作者名单后重新分派。", true);
    }

    private static ArchiveReviewTask? ReplayReviewTask(ArchiveDocument record, Guid id, string digest)
    {
        var task = record.ReviewTasks.FirstOrDefault(item => item.Id == id);
        if (task is not null && !string.Equals(task.Signature, digest, StringComparison.Ordinal)) throw Conflict();
        return task;
    }

    private async Task<RemoteReviewTask> DescribeTaskAsync(ArchiveDocument record, ArchiveReviewTask task, ServicePrincipal caller,
        CancellationToken token) => DescribeReviewTask(record, task, caller, await ReadFileSpaceAsync(caller.TenantId, token));

    private RemoteReviewTask DescribeReviewTask(ArchiveDocument record, ArchiveReviewTask task, ServicePrincipal caller, FileSpaceState space) =>
        new(task.Id, record.Id, EffectiveName(record, Placement(space, record.Id)), task.Title, task.Due, task.Source,
            InboxDisplayName(record.Tenant, task.Creator), InboxDisplayName(record.Tenant, task.Assignee), task.CreatedAt,
            task.Version, task.CompletedAt, task.Assignee == caller.SubjectId, task.Creator == caller.SubjectId);

    private static bool VisibleReviewTask(ArchiveDocument record, ArchiveReviewTask task, Guid subject)
        => subject == record.Owner || subject == task.Creator || subject == task.Assignee;

    private static ImmutableArray<RemoteReviewMessage> AddReviewTaskCounts(ArchiveDocument record, Guid subject, RemoteReviewPage page)
    {
        if (record.ReviewTasks.IsEmpty || page.Messages.IsEmpty) return page.Messages;
        var counts = record.ReviewTasks.Where(task => task.CompletedAt is null && VisibleReviewTask(record, task, subject) &&
                (record.Kind != DocumentKind.Pdf || task.Source.Revision == page.Revision))
            .GroupBy(task => task.Source.Anchor.ThreadId).ToDictionary(group => group.Key, group => group.Count());
        return [.. page.Messages.Select(message => message.IsReply ? message
            : message with { OpenTasks = counts.GetValueOrDefault(message.ThreadId) })];
    }

    internal static bool ValidReviewTasks(ArchiveDocument record)
    {
        var ids = new HashSet<Guid>();
        return !record.ReviewTasks.IsDefault && record.ReviewTasks.Length <= MaximumTasksPerDocument &&
            record.ReviewTasks.All(task => task is { Source.Anchor: { Position: > 0, Offset: >= 0 } anchor } &&
                task.Id != Guid.Empty && ids.Add(task.Id) && task.Creator != Guid.Empty && task.Assignee != Guid.Empty &&
                IsDigest(task.Signature) && ValidReviewTitle(task.Title) && task.Source.Revision >= 0 && task.Source.Revision < record.Versions.Length &&
                anchor.TargetId != Guid.Empty && anchor.ThreadId != Guid.Empty && (anchor.Cell is null || anchor.Cell.Length <= 24) &&
                task.Source.Location is { Length: <= MaximumReviewContext } && task.Source.Author is { Length: <= MaximumReviewContext } &&
                task.Source.Excerpt is { Length: <= MaximumReviewContext } && task.CreatedAt != default && task.CreatedAt.Offset == TimeSpan.Zero &&
                task.Version >= 0 && (task.CompletedAt is null || task.CompletedAt.Value.Offset == TimeSpan.Zero));
    }

    private static bool ValidReviewTitle(string? title) => title is { Length: > 0 and <= RemoteReviewTaskAssignment.MaximumTitleLength } &&
        !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl);

    private static string ReviewContext(string value)
    {
        if (value.Length <= MaximumReviewContext) return value;
        int end = MaximumReviewContext - 1;
        return value[..(char.IsHighSurrogate(value[end - 1]) ? end - 1 : end)] + "…";
    }
}
