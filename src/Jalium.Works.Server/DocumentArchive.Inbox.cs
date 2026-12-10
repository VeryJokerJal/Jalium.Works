using System.Collections.Immutable;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record ArchiveInboxEvent(Guid Id, Guid Recipient, Guid Sender, RemoteInboxEventKind Kind,
    long Revision, DateTimeOffset CreatedAt, Guid? ApprovalId = null, RemoteSyncConflict? Conflict = null);

internal sealed record InboxAccountState(int Schema, Guid Subject, long PreferencesVersion, RemoteInboxPreferences Preferences,
    DateTimeOffset? QuietFrom, ImmutableArray<Guid> Seen);

internal static class InboxAccountStore
{
    internal const string DirectoryName = "inbox";
    internal const int MaximumBytes = 32 * 1024;
    internal const int MaximumSeen = 512;

    internal static async Task<InboxAccountState> ReadAsync(string path, Guid subject, CancellationToken token)
    {
        if (!File.Exists(path)) return new(1, subject, 0, new(), null, []);
        if (new FileInfo(path).Length is <= 0 or > MaximumBytes) throw Invalid();
        var state = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(path, token), ServiceJson.Default.InboxAccountState);
        if (state is not { Schema: 1, Preferences: not null, PreferencesVersion: >= 0 } || state.Subject != subject ||
            state.Seen.IsDefault || state.Seen.Length > MaximumSeen ||
            state.Seen.Contains(Guid.Empty) || state.Seen.Distinct().Count() != state.Seen.Length ||
            (state.QuietFrom is null) != (state.Preferences.QuietUntil is null) ||
            state.QuietFrom is { } first && (first == default || first.Offset != TimeSpan.Zero ||
                state.Preferences.QuietUntil!.Value.Offset != TimeSpan.Zero || state.Preferences.QuietUntil <= first))
            throw Invalid();
        return state;
    }

    internal static Task WriteAsync(string path, InboxAccountState state, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return AtomicFile.WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(state, ServiceJson.Default.InboxAccountState), true, token);
    }

    private static InvalidDataException Invalid() => new("通知接收设置的结构无效。");
}

internal sealed partial class DocumentArchive
{
    private const int MaximumInboxEventsPerDocument = 512;
    private const int InboxPageSize = 120;

    internal Task<RemoteInboxSnapshot> ReadInboxAsync(ServicePrincipal caller, CancellationToken token) =>
        Locked(async () => await BuildInboxAsync(caller, await ReadInboxAccountAsync(caller, token), token), token);

    internal Task<RemoteInboxSnapshot> SetInboxPreferencesAsync(ServicePrincipal caller, RemoteInboxPreferenceChange change, CancellationToken token) =>
        Locked(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            if (change.BaseVersion < 0 || change.Preferences is not { } requested)
                throw Invalid("请检查通知偏好。");

            var state = await ReadInboxAccountAsync(caller, token);
            var settings = requested with { QuietUntil = requested.QuietUntil > now ? requested.QuietUntil.Value.ToUniversalTime() : null };
            if (ActivePreferences(state, now) == settings) return await BuildInboxAsync(caller, state, token);
            if (state.PreferencesVersion != change.BaseVersion)
                throw Error(409, "INBOX_PREFERENCES_CONFLICT", "通知偏好已更新。", "刷新通知后重新设置。", true);

            var updated = state with
            {
                PreferencesVersion = state.PreferencesVersion + 1,
                Preferences = settings,
                QuietFrom = settings.QuietUntil is null ? null : state.Preferences.QuietUntil > now ? state.QuietFrom : now
            };
            await InboxAccountStore.WriteAsync(InboxAccountPath(caller), updated, token);
            return await BuildInboxAsync(caller, updated, token);
        }, token);

    internal Task<RemoteInboxSnapshot> MarkInboxReadAsync(ServicePrincipal caller, RemoteInboxReadRequest request, CancellationToken token) =>
        Locked(async () =>
        {
            bool hasIds = !request.Ids.IsDefaultOrEmpty;
            if (request.All == hasIds || hasIds && (request.Ids.Length > InboxPageSize || request.Ids.Contains(Guid.Empty)))
                throw Invalid("请选择需要设为已读的通知。");

            var state = await ReadInboxAccountAsync(caller, token);
            var page = await BuildInboxAsync(caller, state, token);
            var requested = request.All ? null : request.Ids.ToHashSet();
            var eligible = page.Items.Where(item => !item.IsRead && (requested is null || requested.Contains(item.Id)))
                .Select(item => item.Id).ToArray();
            if (eligible.Length == 0) return page;
            var seen = state.Seen.AddRange(eligible);
            if (seen.Length > InboxAccountStore.MaximumSeen) seen = seen.RemoveRange(0, seen.Length - InboxAccountStore.MaximumSeen);
            await InboxAccountStore.WriteAsync(InboxAccountPath(caller), state with { Seen = seen }, token);
            var marked = eligible.ToHashSet();
            return page with
            {
                UnreadCount = page.UnreadCount - marked.Count,
                Items = [.. page.Items.Select(item => marked.Contains(item.Id) ? item with { IsRead = true } : item)]
            };
        }, token);

    private async Task<RemoteInboxSnapshot> BuildInboxAsync(ServicePrincipal caller, InboxAccountState state, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var preferences = ActivePreferences(state, now);
        var quietFrom = preferences.QuietUntil is null ? null : state.QuietFrom;
        var catalog = await ReadFileCatalogAsync(caller.TenantId, token);
        var space = await ReadFileSpaceAsync(caller.TenantId, token);
        var seen = state.Seen.ToHashSet();
        var items = (from document in catalog
                     where RoleFor(document, caller) is not null && !space.IsTrashed(document.Id)
                     from notice in document.InboxEvents
                     where notice.Recipient == caller.SubjectId && (quietFrom is null || notice.CreatedAt < quietFrom.Value)
                     orderby notice.CreatedAt descending, notice.Id descending
                     select new RemoteInboxItem(notice.Id, notice.Kind, document.Id, EffectiveName(document, Placement(space, document.Id)),
                         notice.Revision, InboxDisplayName(caller.TenantId, notice.Sender), notice.CreatedAt, seen.Contains(notice.Id))
                     { ApprovalId = notice.ApprovalId, Conflict = notice.Conflict })
            .Take(InboxPageSize).ToImmutableArray();
        return new(state.PreferencesVersion, preferences, items.Count(item => !item.IsRead), items);
    }

    private static RemoteInboxPreferences ActivePreferences(InboxAccountState state, DateTimeOffset now) =>
        state.Preferences.QuietUntil > now ? state.Preferences : state.Preferences with { QuietUntil = null };

    private Task<InboxAccountState> ReadInboxAccountAsync(ServicePrincipal caller, CancellationToken token) =>
        InboxAccountStore.ReadAsync(InboxAccountPath(caller), caller.SubjectId, token);

    private string InboxAccountPath(ServicePrincipal caller) =>
        Path.Combine(Tenant(caller.TenantId), InboxAccountStore.DirectoryName, caller.SubjectId.ToString("N") + ".json");

    internal Task<RemoteReviewRecipients> ListReviewRecipientsAsync(LinkTicket ticket, CancellationToken token) => Locked(async () =>
    {
        var (record, _) = await RequireReviewer(ticket, false, token);
        if (!CanMentionInReview(record, ticket))
            throw LinkForbidden("选择提及对象需要该文档的账户访问权。");
        var recipients = record.Shares.Keys.Append(record.Owner)
            .Where(subject => CanReceiveReviewMention(record, ticket.Subject, subject))
            .Select(subject => new RemoteReviewRecipient(subject, InboxDisplayName(record.Tenant, subject)))
            .OrderBy(person => person.Name, StringComparer.Ordinal).ThenBy(person => person.SubjectId);
        return new RemoteReviewRecipients([.. recipients])
        { Self = new(ticket.Subject, InboxDisplayName(record.Tenant, ticket.Subject)) };
    }, token);

    private bool CanMentionInReview(ArchiveDocument record, LinkTicket ticket) =>
        ticket.Subject != ticket.Identity.Link && HasDocumentAccountAccess(record, ticket.Subject);

    private bool CanReceiveReviewMention(ArchiveDocument record, Guid sender, Guid recipient) =>
        sender != recipient && HasDocumentAccountAccess(record, recipient);

    private bool HasDocumentAccountAccess(ArchiveDocument record, Guid subject) =>
        _configuration.ContainsSubject(record.Tenant, subject) && RoleFor(record, new(record.Tenant, subject)) is not null;

    private async Task<ArchiveDocument> RecordReviewMentionsAsync(ArchiveDocument record, LinkTicket ticket, RemoteDocumentVersion version,
        ImmutableArray<Guid> recipients, CancellationToken token)
    {
        if (!CanMentionInReview(record, ticket) || recipients.Any(subject => !CanReceiveReviewMention(record, ticket.Subject, subject)))
            throw Error(409, "REVIEW_RECIPIENT_UNAVAILABLE", "有提及对象已无法接收这条批注。", "刷新提及名单，确认收件人后重试。", true);
        var events = ImmutableArray.CreateBuilder<ArchiveInboxEvent>();
        foreach (var recipient in recipients)
        {
            var account = await ReadInboxAccountAsync(new(record.Tenant, recipient), token);
            if (account.Preferences.ReviewMentions)
                events.Add(new(Guid.NewGuid(), recipient, ticket.Subject, RemoteInboxEventKind.ReviewMention, version.Revision, version.CreatedAt));
        }
        return AddInboxEvents(record, events.ToImmutable());
    }

    private async Task<ArchiveDocument> RecordShareAsync(ArchiveDocument record, Guid subject, CancellationToken token)
    {
        var account = await ReadInboxAccountAsync(new(record.Tenant, subject), token);
        return account.Preferences.DocumentShares ? AddInboxEvents(record,
            [new(Guid.NewGuid(), subject, record.Owner, RemoteInboxEventKind.DocumentShared, record.Current.Revision, DateTimeOffset.UtcNow)]) : record;
    }

    private async Task<ArchiveDocument> RecordApprovalNoticeAsync(ArchiveDocument record, Guid approvalId, Guid sender,
        Guid recipient, long revision, RemoteInboxEventKind kind, CancellationToken token)
    {
        if (sender == recipient || !HasDocumentAccountAccess(record, recipient)) return record;
        var account = await ReadInboxAccountAsync(new(record.Tenant, recipient), token);
        return account.Preferences.Approvals ? AddInboxEvents(record,
            [new(Guid.NewGuid(), recipient, sender, kind, revision, DateTimeOffset.UtcNow, approvalId)]) : record;
    }

    private async Task<ArchiveDocument> AddSyncConflictNoticeAsync(ArchiveDocument record, Guid noticeId, Guid subject,
        long revision, RemoteSyncConflict conflict, CancellationToken token)
    {
        if (!HasDocumentAccountAccess(record, subject) || record.InboxEvents.Any(entry => entry.Id == noticeId)) return record;
        var account = await ReadInboxAccountAsync(new(record.Tenant, subject), token);
        return account.Preferences.SyncConflicts ? AddInboxEvents(record,
            [new(noticeId, subject, subject, RemoteInboxEventKind.SyncConflict, revision, DateTimeOffset.UtcNow, Conflict: conflict)]) : record;
    }

    private static ArchiveDocument AddInboxEvents(ArchiveDocument record, ImmutableArray<ArchiveInboxEvent> events)
    {
        if (events.IsEmpty) return record;
        var history = record.InboxEvents.AddRange(events);
        if (history.Length > MaximumInboxEventsPerDocument) history = history.RemoveRange(0, history.Length - MaximumInboxEventsPerDocument);
        return record with { InboxEvents = history };
    }

    private static ImmutableArray<ArchiveInboxEvent> RemoveInboxEventsFor(ArchiveDocument record, Guid subject) =>
        record.InboxEvents.RemoveAll(notice => notice.Recipient == subject);

    internal static bool ValidInboxEvents(ArchiveDocument record)
    {
        var ids = new HashSet<Guid>();
        return !record.InboxEvents.IsDefault && record.InboxEvents.Length <= MaximumInboxEventsPerDocument &&
            record.InboxEvents.All(entry => entry is not null && entry.Id != Guid.Empty && ids.Add(entry.Id) &&
                entry.Recipient != Guid.Empty && entry.Sender != Guid.Empty &&
                (entry.Sender == entry.Recipient) == (entry.Kind == RemoteInboxEventKind.SyncConflict) &&
                entry.Revision >= 0 && entry.Revision < record.Versions.Length && Enum.IsDefined(entry.Kind) &&
                entry.CreatedAt != default && entry.CreatedAt.Offset == TimeSpan.Zero &&
                ValidInboxReference(record, entry));
    }

    private static bool ValidInboxReference(ArchiveDocument record, ArchiveInboxEvent entry)
    {
        if (entry.Kind == RemoteInboxEventKind.SyncConflict)
        {
            if (entry.ApprovalId is not null || entry.Conflict is not { BaseRevision: >= 0 } conflict ||
                conflict.ComparedRevision <= conflict.BaseRevision) return false;
            return conflict.Kind switch
            {
                RemoteSyncConflictKind.OfflineCopy => entry.Id == record.Id && entry.Revision == 0 && record.Owner == entry.Recipient &&
                    record.Versions[0].Public.ConflictOf is { } source && source != Guid.Empty &&
                    record.Versions[0].Public.ConflictBaseRevision == conflict.BaseRevision,
                RemoteSyncConflictKind.SharedMerge => entry.Revision == conflict.ComparedRevision &&
                    record.SharedConflictNoticeIds.Contains(entry.Id),
                _ => false
            };
        }

        return entry.Conflict is null && (entry.Kind switch
        {
            RemoteInboxEventKind.ApprovalRequested or RemoteInboxEventKind.ApprovalDecided => ValidApprovalInboxEvent(record, entry),
            RemoteInboxEventKind.ReviewTaskAssigned => entry.ApprovalId is null && record.ReviewTasks.Any(task => task.Id == entry.Id &&
                task.Creator == entry.Sender && task.Assignee == entry.Recipient && task.Source.Revision == entry.Revision),
            _ => entry.ApprovalId is null
        });
    }

    private string InboxDisplayName(Guid tenant, Guid subject) =>
        _configuration.DisplayName(tenant, subject) ?? "审阅者 " + Convert.ToHexString(ReviewIdentity(new(tenant, subject)).AsSpan(16, 4));
}
