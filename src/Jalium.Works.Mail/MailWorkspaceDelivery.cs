using System.Collections.Immutable;
using MimeKit;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspaceSession
{
    private const int MaximumAccounts = 16;
    private const int MaximumOutbox = 256;
    private const int MaximumSendAttempts = 6;

    public async Task<MailDeliverySnapshot> GetDeliverySnapshotAsync(CancellationToken cancellationToken = default)
    {
        await using var dispatch = TryAcquireDispatch();
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (dispatch is not null) state = await RecoverDispatchAsync(state, cancellationToken).ConfigureAwait(false);
        return new(state.Revision, state.Accounts, state.Outbox.Select(entry => entry.Item).OrderByDescending(item => item.QueuedAt).ToImmutableArray());
    }

    /// <summary>Registers a separate mailbox profile. Passwords and access tokens are never included.</summary>
    public async Task<MailAccount> AddAccountAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ValidateAccount(account);

        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (state.Accounts.FirstOrDefault(value => value.Id == account.Id) is { } saved)
            return saved == account ? saved : throw new InvalidOperationException("此邮箱配置已存在，请为更换的服务器添加独立账户。");
        if (state.Messages.Any(entry => entry.Item.AccountId == account.Id) ||
            state.Outbox.Any(entry => entry.Item.AccountId == account.Id) ||
            state.RecordedSubmissions.Any(item => item.AccountId == account.Id))
            throw new InvalidOperationException("请为新邮箱配置分配新的账户标识。");
        if (state.Accounts.Length >= MaximumAccounts)
            throw new InvalidDataException("本地邮箱最多可添加 16 个账户。");
        await WriteAsync(state with { Revision = Next(state.Revision), Accounts = state.Accounts.Add(account) }, cancellationToken).ConfigureAwait(false);
        return account;
    }

    public async Task RemoveAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await AcquireSyncAsync(accountId, cancellationToken).ConfigureAwait(false);
        await using var rulesLock = await AcquireRuleBookAsync(cancellationToken).ConfigureAwait(false);
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var account = FindAccount(state, accountId);
        if (state.Outbox.Any(entry => entry.Item.AccountId == accountId && IsPending(entry.Item.Status)))
            throw new InvalidOperationException("请先取消该账户尚未完成的发件箱任务。");
        await WriteAsync(state with
        {
            Revision = Next(state.Revision), Accounts = state.Accounts.Remove(account),
            Rules = state.Rules.RemoveAll(rule => rule.AccountId == accountId),
            RuleRevision = state.Rules.Any(rule => rule.AccountId == accountId) ? Next(state.RuleRevision) : state.RuleRevision,
            Deployments = state.Deployments.RemoveAll(plan => plan.AccountId == accountId),
            InboxCursors = state.InboxCursors.RemoveAll(item => item.AccountId == accountId)
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a frozen draft revision and its attachments. Repeating the same request returns its existing item.</summary>
    public Task<MailOutboxItem> QueueDraftAsync(Guid accountId, Guid draftId, long draftRevision, DateTimeOffset? notBefore = null,
        ImmutableArray<MailAttachmentSource> attachments = default, CancellationToken cancellationToken = default) =>
        QueueDraftCoreAsync(accountId, draftId, draftRevision, notBefore, attachments, null, cancellationToken);

    /// <summary>Freezes the signed or signed-and-encrypted MIME message before queueing it. No key material is persisted.</summary>
    public Task<MailOutboxItem> QueueProtectedDraftAsync(Guid accountId, Guid draftId, long draftRevision,
        MailSmimeProtection protection, DateTimeOffset? notBefore = null, ImmutableArray<MailAttachmentSource> attachments = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(protection);
        return QueueDraftCoreAsync(accountId, draftId, draftRevision, notBefore, attachments, protection, cancellationToken);
    }

    private async Task<MailOutboxItem> QueueDraftCoreAsync(Guid accountId, Guid draftId, long draftRevision,
        DateTimeOffset? notBefore, ImmutableArray<MailAttachmentSource> attachments, MailSmimeProtection? protection,
        CancellationToken cancellationToken)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var account = FindAccount(state, accountId);
        var previous = state.Outbox.Select(entry => entry.Item).Concat(state.RecordedSubmissions)
            .FirstOrDefault(item => item.DraftId == draftId && item.DraftRevision == draftRevision && item.Status != MailOutboxStatus.Cancelled);
        if (previous is not null)
        {
            if (previous.AccountId != accountId)
                throw new InvalidOperationException("该草稿修订已由另一个账户加入发件箱。");
            if (previous.Protection != (protection?.Mode ?? MailProtection.None))
                throw new InvalidOperationException("该修订已按不同的保护方式提交，请先核对发件箱。");
            return previous;
        }
        var draft = FindDraft(state, draftId);
        CheckRevision(draftRevision, draft.Revision);
        if (state.Outbox.Length >= MaximumOutbox)
            throw new InvalidDataException("发件箱已达到 256 项，请先清理已完成的记录。");

        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var messageId = $"{id:N}@{account.Address[(account.Address.LastIndexOf('@') + 1)..]}";
        var bytes = await MailMime.BuildOutboxAsync(draft, account, messageId, now, attachments, cancellationToken, protection).ConfigureAwait(false);
        if (state.Outbox.Sum(entry => (long)entry.Size) + bytes.Length > MaximumStoredBytes)
            throw new InvalidDataException("本地发件箱已达到 512 MB。");
        var item = new MailOutboxItem(id, accountId, draftId, draftRevision, draft.Subject, messageId, now,
            notBefore is { } due && due > now ? due.ToUniversalTime() : now, MailOutboxStatus.Queued, 0)
        { Protection = protection?.Mode ?? MailProtection.None };
        Directory.CreateDirectory(_outbox);
        var file = OutboxPath(id);
        await MailLocalFiles.WriteAtomicAsync(file, (stream, token) => stream.WriteAsync(bytes.AsMemory(), token).AsTask(),
            cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAsync(state with { Revision = Next(state.Revision), Outbox = state.Outbox.Add(new(item, bytes.Length, MailMime.Identity(bytes))) },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(file);
            throw;
        }
        return item;
    }

    /// <summary>Attempts one due submission for the selected mailbox profile.</summary>
    public async Task<MailOutboxItem?> SubmitNextAsync(Guid accountId, string credential, CancellationToken cancellationToken = default)
    {
        ValidateCredential(credential);
        cancellationToken.ThrowIfCancellationRequested();
        await using var dispatch = TryAcquireDispatch();
        if (dispatch is null) return null;

        MailAccount account;
        MailOutboxItem sending;
        byte[] bytes;
        await using (var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = await RecoverDispatchAsync(await ReadAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            account = FindAccount(state, accountId);
            var now = DateTimeOffset.UtcNow;
            var entry = state.Outbox.Where(item => item.Item.AccountId == accountId && CanDispatch(item.Item, now))
                .OrderBy(item => item.Item.DueAt).ThenBy(item => item.Item.QueuedAt).FirstOrDefault();
            if (entry is null) return null;
            try { bytes = await ReadOutboxAsync(entry, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                var invalid = entry.Item with { Status = MailOutboxStatus.Rejected, StatusDetail = "发件箱副本已损坏或不可读取。" };
                await CommitOutboxAsync(state, entry, invalid, cancellationToken).ConfigureAwait(false);
                return invalid;
            }
            sending = entry.Item with { Status = MailOutboxStatus.Sending, Attempts = checked(entry.Item.Attempts + 1), StatusDetail = null };
            await CommitOutboxAsync(state, entry, sending, cancellationToken).ConfigureAwait(false);
        }

        var result = await _transport.SubmitAsync(account, credential, bytes, cancellationToken).ConfigureAwait(false);
        var completedAt = DateTimeOffset.UtcNow;
        var status = result.Status == MailOutboxStatus.RetryScheduled && sending.Attempts >= MaximumSendAttempts
            ? MailOutboxStatus.Rejected : result.Status;
        var completed = sending with
        {
            Status = status, StatusDetail = result.Detail,
            AcceptedAt = status == MailOutboxStatus.Sent ? completedAt : null,
            DueAt = status == MailOutboxStatus.RetryScheduled ? completedAt.AddMinutes(Math.Pow(2, sending.Attempts - 1)) : sending.DueAt
        };
        await using (var handle = await AcquireAsync(CancellationToken.None).ConfigureAwait(false))
        {
            var state = await ReadAsync(CancellationToken.None).ConfigureAwait(false);
            await CommitOutboxAsync(state, FindOutbox(state, completed.Id), completed, CancellationToken.None).ConfigureAwait(false);
        }
        return completed;
    }

    /// <summary>Checks the server's Sent mailbox when SMTP acceptance was interrupted.</summary>
    public async Task<MailOutboxItem> CheckSubmissionAsync(Guid id, string credential, CancellationToken cancellationToken = default)
    {
        ValidateCredential(credential);
        await using var dispatch = TryAcquireDispatch() ?? throw new InvalidOperationException("发件箱正在处理另一封邮件。");
        MailOutboxItem item;
        MailAccount account;
        await using (var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = await RecoverDispatchAsync(await ReadAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            item = FindOutbox(state, id).Item;
            if (item.Status != MailOutboxStatus.DeliveryUnknown) return item;
            account = FindAccount(state, item.AccountId);
        }

        var found = await _transport.FindSentAsync(account, credential, item.MessageId, cancellationToken).ConfigureAwait(false);
        await using (var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var entry = FindOutbox(state, id);
            if (entry.Item.Status != MailOutboxStatus.DeliveryUnknown) return entry.Item;
            item = found == true ? item with
            {
                Status = MailOutboxStatus.Sent, AcceptedAt = DateTimeOffset.UtcNow, StatusDetail = "已在服务器的已发送文件夹核实。"
            } : item with
            {
                StatusDetail = found is null ? "服务器未提供可识别的已发送文件夹。" : "服务器的已发送文件夹还没有该邮件的回执。"
            };
            await CommitOutboxAsync(state, entry, item, cancellationToken).ConfigureAwait(false);
            return item;
        }
    }

    public Task<MailOutboxItem> RetryOutboxAsync(Guid id, CancellationToken cancellationToken = default) =>
        UpdateOutboxAsync(id, item => item.Status is MailOutboxStatus.Rejected or MailOutboxStatus.RetryScheduled
            ? item with { Status = MailOutboxStatus.Queued, Attempts = 0, DueAt = DateTimeOffset.UtcNow, StatusDetail = null }
            : throw new InvalidOperationException("当前发件箱状态无法安排重试。"), cancellationToken);

    public Task<MailOutboxItem> CancelOutboxAsync(Guid id, CancellationToken cancellationToken = default) =>
        UpdateOutboxAsync(id, item => item.Status is MailOutboxStatus.Queued or MailOutboxStatus.RetryScheduled or MailOutboxStatus.Rejected
            ? item with { Status = MailOutboxStatus.Cancelled, StatusDetail = null }
            : throw new InvalidOperationException("当前发件箱状态无法取消。"), cancellationToken);

    /// <summary>Stops checking an uncertain submission while preserving its identity and unresolved result.</summary>
    public Task<MailOutboxItem> StopCheckingSubmissionAsync(Guid id, CancellationToken cancellationToken = default) =>
        UpdateOutboxAsync(id, item => item.Status == MailOutboxStatus.DeliveryUnknown
            ? item with { Status = MailOutboxStatus.Unconfirmed, StatusDetail = "已停止核查，投递结果未确认。" }
            : throw new InvalidOperationException("仅可结束投递结果未知的核查。"), cancellationToken);

    public async Task RemoveOutboxItemAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var entry = FindOutbox(state, id);
        if (IsPending(entry.Item.Status)) throw new InvalidOperationException("只可清除已结束的记录。");
        var recorded = state.RecordedSubmissions;
        if (entry.Item.Status != MailOutboxStatus.Cancelled &&
            state.Drafts.Any(draft => draft.Id == entry.Item.DraftId && draft.Revision == entry.Item.DraftRevision))
            recorded = recorded.Add(entry.Item);
        await WriteAsync(state with
        {
            Revision = Next(state.Revision), Outbox = state.Outbox.Remove(entry), RecordedSubmissions = recorded
        }, cancellationToken).ConfigureAwait(false);
        File.Delete(OutboxPath(id));
    }

    private async Task<MailOutboxItem> UpdateOutboxAsync(Guid id, Func<MailOutboxItem, MailOutboxItem> update, CancellationToken token)
    {
        await using var handle = await AcquireAsync(token).ConfigureAwait(false);
        var state = await ReadAsync(token).ConfigureAwait(false);
        var entry = FindOutbox(state, id);
        var item = update(entry.Item);
        await CommitOutboxAsync(state, entry, item, token).ConfigureAwait(false);
        return item;
    }

    private Task CommitOutboxAsync(MailStoreState state, MailOutboxEntry entry, MailOutboxItem replacement, CancellationToken token) =>
        WriteAsync(state with { Revision = Next(state.Revision), Outbox = state.Outbox.Replace(entry, entry with { Item = replacement }) }, token);

    private async Task<MailStoreState> RecoverDispatchAsync(MailStoreState state, CancellationToken token)
    {
        if (!state.Outbox.Any(entry => entry.Item.Status == MailOutboxStatus.Sending)) return state;
        state = state with
        {
            Revision = Next(state.Revision),
            Outbox = state.Outbox.Select(entry => entry.Item.Status == MailOutboxStatus.Sending ? entry with
            {
                Item = entry.Item with { Status = MailOutboxStatus.DeliveryUnknown, StatusDetail = "发送中断，请先核查服务器回执。" }
            } : entry).ToImmutableArray()
        };
        await WriteAsync(state, token).ConfigureAwait(false);
        return state;
    }

    private async Task<byte[]> ReadOutboxAsync(MailOutboxEntry entry, CancellationToken token)
    {
        await using var input = new FileStream(OutboxPath(entry.Item.Id), FileMode.Open, FileAccess.Read, FileShare.Read, 32768, useAsync: true);
        if (input.Length != entry.Size) throw new InvalidDataException("发件箱副本的大小已变化。");
        var bytes = await MailMime.ReadEmlAsync(input, token).ConfigureAwait(false);
        if (MailMime.Identity(bytes) != entry.Digest) throw new InvalidDataException("发件箱副本的内容已变化。");
        return bytes;
    }

    private FileStream? TryAcquireDispatch()
    {
        try { return new FileStream(Path.Combine(StoragePath, "mail-dispatch.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    private Task<FileStream> AcquireSyncAsync(Guid accountId, CancellationToken token) =>
        MailLocalFiles.AcquireAsync(Path.Combine(StoragePath, $"mail-sync-{accountId:N}.lock"), token);

    private string OutboxPath(Guid id) => Path.Combine(_outbox, id.ToString("N") + ".eml");
    private static MailAccount FindAccount(MailStoreState state, Guid accountId) =>
        state.Accounts.FirstOrDefault(account => account.Id == accountId) ?? throw new KeyNotFoundException("邮箱账户不存在。");
    private static MailOutboxEntry FindOutbox(MailStoreState state, Guid id) =>
        state.Outbox.FirstOrDefault(entry => entry.Item.Id == id) ?? throw new KeyNotFoundException("发件箱记录不存在。");

    private static bool CanDispatch(MailOutboxItem item, DateTimeOffset now) =>
        item.DueAt <= now && item.Status is MailOutboxStatus.Queued or MailOutboxStatus.RetryScheduled;
    private static bool IsPending(MailOutboxStatus status) =>
        status is not (MailOutboxStatus.Sent or MailOutboxStatus.Cancelled or MailOutboxStatus.Unconfirmed);

    private static void ValidateDeliveryState(MailStoreState state)
    {
        if (state.Accounts.IsDefault || state.Accounts.Length > MaximumAccounts || state.Outbox.IsDefault ||
            state.Outbox.Length > MaximumOutbox || state.InboxCursors.IsDefault || state.InboxCursors.Length > MaximumAccounts ||
            state.RecordedSubmissions.IsDefault || state.RecordedSubmissions.Length > MaximumDrafts)
            throw new InvalidDataException("邮箱账户或发件箱索引无效。");
        var accountIds = new HashSet<Guid>();
        foreach (var account in state.Accounts)
        {
            ValidateAccount(account);
            if (!accountIds.Add(account.Id)) throw new InvalidDataException("邮箱账户标识重复。");
        }
        var entryIds = new HashSet<Guid>();
        var submittedDrafts = new HashSet<Guid>();
        foreach (var item in state.RecordedSubmissions)
            if (item is not { Status: MailOutboxStatus.Sent or MailOutboxStatus.Unconfirmed } || item.Id == Guid.Empty ||
                !entryIds.Add(item.Id) || item.AccountId == Guid.Empty || !Enum.IsDefined(item.Protection) || !submittedDrafts.Add(item.DraftId) ||
                !state.Drafts.Any(draft => draft.Id == item.DraftId && draft.Revision == item.DraftRevision))
                throw new InvalidDataException("草稿的投递记录无效。");
        foreach (var entry in state.Outbox)
        {
            if (entry?.Item is not { } item || item.Id == Guid.Empty || !entryIds.Add(item.Id) || item.AccountId == Guid.Empty ||
                item.DraftId == Guid.Empty || item.DraftRevision < 1 || !Enum.IsDefined(item.Status) || !Enum.IsDefined(item.Protection) || item.Attempts < 0 ||
                IsPending(item.Status) && !accountIds.Contains(item.AccountId) ||
                entry.Size is <= 0 or > MailMime.MaximumMessageBytes || !IsId(entry.Digest))
                throw new InvalidDataException("发件箱记录无效。");
        }
        var cursors = new HashSet<Guid>();
        foreach (var cursor in state.InboxCursors)
            if (cursor is null || !accountIds.Contains(cursor.AccountId) || !cursors.Add(cursor.AccountId) || cursor.Validity == 0)
                throw new InvalidDataException("收件同步游标无效。");
    }

    internal static void ValidateAccount(MailAccount account)
    {
        if (account is null || account.Id == Guid.Empty || !ValidField(account.DisplayName, 120) ||
            !ValidField(account.Address, 320) || !MailMime.IsDeliverableAddress(account.Address) ||
            !ValidField(account.UserName, 320) || !Enum.IsDefined(account.Authentication) ||
            !ValidServer(account.Incoming) || !ValidServer(account.Outgoing))
            throw new InvalidDataException("请检查账户地址、登录名、主机名及端口。");
        if (!MailboxAddress.TryParse(account.Address, out var address) || address.Address != account.Address)
            throw new InvalidDataException("请输入单个邮箱地址。");

        static bool ValidServer(MailServer? server) => server is { Port: >= 1 and <= 65535 } && ValidField(server.Host, 253) &&
            Uri.CheckHostName(server.Host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
            Enum.IsDefined(server.Security);
        static bool ValidField(string? value, int maximum) => value is { Length: > 0 } && value.Length <= maximum &&
            !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    }

    private static void ValidateCredential(string credential)
    {
        if (string.IsNullOrWhiteSpace(credential) || credential.Length > 16384 || credential.Any(char.IsControl))
            throw new ArgumentException("请输入有效的邮箱凭证。", nameof(credential));
    }
}
