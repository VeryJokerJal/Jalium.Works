using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Mail;

public static partial class MailSdk
{
    public const string ThemeUri = "/Jalium.Works.Mail;component/Themes/Mail.jalxaml";

    public static async Task<MailWorkspaceSession> OpenWorkspaceAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storagePath);
        if (!Path.IsPathFullyQualified(storagePath)) throw new ArgumentException("本地邮箱需要绝对目录路径。", nameof(storagePath));
        var session = new MailWorkspaceSession(Path.GetFullPath(storagePath));
        await session.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }
}

/// <summary>A bounded file-backed mailbox with revisioned local updates.</summary>
public sealed partial class MailWorkspaceSession
{
    private const int MaximumManifestBytes = 32 * 1024 * 1024;
    private const int MaximumMessages = 500;
    private const int MaximumDrafts = 64;
    private const long MaximumStoredBytes = 512L * 1024 * 1024;
    private static readonly MailStoreState Empty = new(1, 0, [], []);
    private readonly string _manifest;
    private readonly string _messages;
    private readonly string _lock;
    private readonly string _outbox;
    private readonly MailServerTransport _transport;
    private readonly Dictionary<string, MailMessage> _parsed = new(StringComparer.Ordinal);

    internal MailWorkspaceSession(string path, MailServerTransport? transport = null)
    {
        StoragePath = path;
        _messages = Path.Combine(path, "messages");
        _manifest = Path.Combine(path, "mailbox.json");
        _lock = Path.Combine(path, "mailbox.lock");
        _outbox = Path.Combine(path, "outbox");
        _transport = transport ?? new MailServerTransport();
        Directory.CreateDirectory(_messages);
    }

    public string StoragePath { get; }

    public async Task<MailWorkspaceSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        return Snapshot(await ReadAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<MailConversationItem> ImportEmlAsync(Stream source, MailFolder folder = MailFolder.Inbox,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(folder)) throw new ArgumentOutOfRangeException(nameof(folder));
        byte[] data = await MailMime.ReadEmlAsync(source, cancellationToken).ConfigureAwait(false);
        return (await ImportMessageAsync(data, folder, false, cancellationToken).ConfigureAwait(false)).Conversation;
    }

    private async Task<(MailConversationItem Conversation, bool Added)> ImportMessageAsync(byte[] data, MailFolder folder,
        bool migration, CancellationToken cancellationToken)
    {
        if (data.Length is 0 or > MailMime.MaximumMessageBytes) throw new InvalidDataException("归档邮件为空或已超过 32 MB。");
        string id = MailMime.Identity(data);
        var message = await MailMime.InspectAsync(id, data, cancellationToken).ConfigureAwait(false);
        if (migration && message.From.IsEmpty && message.To.IsEmpty && string.IsNullOrWhiteSpace(message.Subject) &&
            string.IsNullOrWhiteSpace(message.MessageId) && message.Date is null)
            throw new InvalidDataException("归档项中没有可识别的邮件头。");
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (state.Messages.FirstOrDefault(entry => entry.Item.Id == id) is { } known)
            return (new(known.Item, Remember(id, message)), false);
        if (state.Messages.Length >= MaximumMessages || state.Messages.Sum(entry => (long)entry.Size) + data.Length > MaximumStoredBytes)
        {
            const string full = "本地邮箱已达到 500 封邮件或 512 MB 的上限。";
            if (migration) throw new MailboxFullException(full);
            throw new InvalidDataException(full);
        }

        var item = new MailItem(id, folder, false, false, [], DateTimeOffset.UtcNow);
        var entry = migration ? new MailStoreEntry(item, data.Length) : ProcessNewMessage(state, new(item, data.Length), message);
        string path = MessagePath(id);
        await MailLocalFiles.WriteAtomicAsync(path, (file, token) => file.WriteAsync(data.AsMemory(), token).AsTask(), cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAsync(state with { Revision = Next(state.Revision), Messages = state.Messages.Add(entry) },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
        return (new(entry.Item, Remember(id, message)), true);
    }

    public async Task<MailConversationItem> GetMessageAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var entry = Find(state, id);
        return new(entry.Item, await ParseStoredAsync(entry, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Searches the current local mailbox. Folder and structured filters can be combined with text.</summary>
    public Task<ImmutableArray<MailConversationItem>> SearchAsync(MailSearchQuery? query = null, CancellationToken cancellationToken = default) =>
        SearchAsync(query, flaggedOnly: false, cancellationToken);

    public Task<ImmutableArray<MailConversationItem>> GetFlaggedAsync(CancellationToken cancellationToken = default) =>
        SearchAsync(null, flaggedOnly: true, cancellationToken);

    private async Task<ImmutableArray<MailConversationItem>> SearchAsync(MailSearchQuery? query, bool flaggedOnly, CancellationToken cancellationToken)
    {
        query ??= new();
        if (query.Folder is { } folder && !Enum.IsDefined(folder)) throw new ArgumentOutOfRangeException(nameof(query));
        if (query.From is { } from && query.Through is { } through && from > through)
            throw new ArgumentException("起始日期需早于截止日期。", nameof(query));
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var result = ImmutableArray.CreateBuilder<MailConversationItem>();
        foreach (var entry in state.Messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (query.Folder is { } selected && selected != entry.Item.Folder) continue;
            if (query.AccountId is { } accountId && accountId != entry.Item.AccountId) continue;
            if (flaggedOnly && (!entry.Item.IsFlagged || entry.Item.Folder == MailFolder.Trash)) continue;
            var message = await ParseStoredAsync(entry, cancellationToken).ConfigureAwait(false);
            if (Matches(message, query)) result.Add(new(entry.Item, message));
        }
        return result.OrderByDescending(item => item.Message.Date ?? item.Item.ImportedAt).ThenBy(item => item.Item.Id, StringComparer.Ordinal).ToImmutableArray();
    }

    public async Task<ImmutableArray<MailConversationItem>> GetThreadAsync(string id, CancellationToken cancellationToken = default)
    {
        var messages = await SearchAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var current = messages.FirstOrDefault(entry => entry.Item.Id == id) ?? throw new KeyNotFoundException("本地邮件不存在。");
        var keys = ThreadKeys(current.Message).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var included = new HashSet<string>(StringComparer.Ordinal) { id };
        bool added;
        do
        {
            added = false;
            foreach (var related in messages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (related.Item.AccountId != current.Item.AccountId || included.Contains(related.Item.Id) ||
                    !ThreadKeys(related.Message).Any(keys.Contains)) continue;
                included.Add(related.Item.Id);
                keys.UnionWith(ThreadKeys(related.Message));
                added = true;
            }
        } while (added);
        return messages.Where(item => included.Contains(item.Item.Id)).Reverse().ToImmutableArray();
    }

    public async Task ExportEmlAsync(string id, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var entry = Find(await ReadAsync(cancellationToken).ConfigureAwait(false), id);
        await using var input = OpenMessage(entry);
        await input.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    public async Task ExportAttachmentAsync(string id, int attachmentIndex, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var entry = Find(await ReadAsync(cancellationToken).ConfigureAwait(false), id);
        await using var input = OpenMessage(entry);
        await MailMime.CopyAttachmentAsync(input, attachmentIndex, destination, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MailWorkspaceSnapshot> UpdateMessagesAsync(IEnumerable<string> ids, MailFolder? folder = null, bool? isRead = null,
        bool? isFlagged = null, ImmutableArray<string>? categories = null, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (folder is { } next && !Enum.IsDefined(next)) throw new ArgumentOutOfRangeException(nameof(folder));
        if (categories is { } labels) ValidateCategories(labels);
        var targets = ids.ToHashSet(StringComparer.Ordinal);
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        CheckRevision(expectedRevision, state.Revision);
        if (targets.Count > state.Messages.Count(entry => targets.Contains(entry.Item.Id))) throw new KeyNotFoundException("本地邮件不存在。");
        var messages = state.Messages.Select(entry => targets.Contains(entry.Item.Id) ? entry with
        {
            Item = entry.Item with { Folder = folder ?? entry.Item.Folder, IsRead = isRead ?? entry.Item.IsRead,
                IsFlagged = isFlagged ?? entry.Item.IsFlagged, Categories = categories ?? entry.Item.Categories }
        } : entry).ToImmutableArray();
        if (!messages.SequenceEqual(state.Messages))
        {
            state = state with { Messages = messages, Revision = Next(state.Revision) };
            await WriteAsync(state, cancellationToken).ConfigureAwait(false);
        }
        return Snapshot(state);
    }

    public async Task<MailWorkspaceSnapshot> DeleteTrashedAsync(string id, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        CheckRevision(expectedRevision, state.Revision);
        var removed = Find(state, id);
        if (removed.Item.Folder != MailFolder.Trash) throw new InvalidOperationException("仅可永久删除回收站中的邮件。");
        state = state with { Messages = state.Messages.Remove(removed), Revision = Next(state.Revision) };
        await WriteAsync(state, cancellationToken).ConfigureAwait(false);
        _parsed.Remove(id);
        File.Delete(MessagePath(id));
        return Snapshot(state);
    }

    public async Task<MailDraft> CreateDraftAsync(CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (state.Drafts.Length >= MaximumDrafts) throw new InvalidDataException("本地邮箱已达到 64 封草稿的上限。");
        var draft = new MailDraft(Guid.NewGuid(), 1, DateTimeOffset.UtcNow);
        await WriteAsync(state with { Revision = Next(state.Revision), Drafts = state.Drafts.Add(draft) }, cancellationToken).ConfigureAwait(false);
        return draft;
    }

    public async Task<MailDraft> SaveDraftAsync(MailDraft draft, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ValidateDraft(draft);
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var current = FindDraft(state, draft.Id);
        CheckRevision(expectedRevision ?? draft.Revision, current.Revision);
        var saved = draft with { Revision = current.Revision, ModifiedAt = current.ModifiedAt };
        if (saved == current) return current;
        saved = saved with { Revision = Next(current.Revision), ModifiedAt = DateTimeOffset.UtcNow };
        await WriteAsync(state with
        {
            Revision = Next(state.Revision), Drafts = state.Drafts.Replace(current, saved),
            RecordedSubmissions = state.RecordedSubmissions.RemoveAll(item => item.DraftId == current.Id)
        }, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    public async Task ExportDraftAsync(Guid id, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var draft = FindDraft(await ReadAsync(cancellationToken).ConfigureAwait(false), id);
        await MailMime.WriteDraftAsync(draft, destination, cancellationToken).ConfigureAwait(false);
    }

    private Task<FileStream> AcquireAsync(CancellationToken token) => MailLocalFiles.AcquireAsync(_lock, token);

    private async Task<MailStoreState> ReadAsync(CancellationToken token)
    {
        if (!File.Exists(_manifest)) return Empty;
        await using var stream = new FileStream(_manifest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, useAsync: true);
        if (stream.Length is <= 0 or > MaximumManifestBytes) throw new InvalidDataException("本地邮箱索引大小无效。");
        try
        {
            var state = await JsonSerializer.DeserializeAsync(stream, MailStoreJson.Default.MailStoreState, token).ConfigureAwait(false);
            if (state is not { Schema: 1, Revision: >= 0 } || state.Messages.IsDefault || state.Messages.Length > MaximumMessages ||
                state.Drafts.IsDefault || state.Drafts.Length > MaximumDrafts) throw new InvalidDataException("本地邮箱索引格式或版本无效。");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in state.Messages)
            {
                if (entry?.Item is not { } item || !IsId(item.Id) || !ids.Add(item.Id) || !Enum.IsDefined(item.Folder) ||
                    entry.Size is <= 0 or > MailMime.MaximumMessageBytes || entry.Digest is { } digest && !IsId(digest) ||
                    item.AccountId == Guid.Empty || entry.Remote is { } remote && (remote.AccountId != item.AccountId ||
                        remote.Validity == 0 || remote.Uid == 0 || entry.Digest is null))
                    throw new InvalidDataException("本地邮箱邮件索引无效。");
                ValidateCategories(item.Categories);
            }
            var drafts = new HashSet<Guid>();
            foreach (var draft in state.Drafts)
            {
                if (draft is null || !drafts.Add(draft.Id)) throw new InvalidDataException("本地草稿标识无效。");
                ValidateDraft(draft);
            }
            ValidateDeliveryState(state);
            ValidateRuleState(state);
            return state;
        }
        catch (JsonException error) { throw new InvalidDataException("本地邮箱索引无法读取。", error); }
    }

    private Task WriteAsync(MailStoreState state, CancellationToken token) => MailLocalFiles.WriteAtomicAsync(_manifest, async (file, ct) =>
    {
        await JsonSerializer.SerializeAsync(file, state, MailStoreJson.Default.MailStoreState, ct).ConfigureAwait(false);
        if (file.Length > MaximumManifestBytes) throw new InvalidDataException("本地草稿和邮件索引超出容量。");
    }, token);

    private async Task<MailMessage> ParseStoredAsync(MailStoreEntry entry, CancellationToken token)
    {
        string id = entry.Item.Id;
        if (_parsed.TryGetValue(id, out var cached)) return cached;
        await using var stream = OpenMessage(entry);
        var bytes = await MailMime.ReadEmlAsync(stream, token).ConfigureAwait(false);
        if (MailMime.Identity(bytes) != (entry.Digest ?? id)) throw new InvalidDataException("本地 EML 内容已发生变化。");
        return Remember(id, await MailMime.InspectAsync(id, bytes, token).ConfigureAwait(false));
    }

    private MailMessage Remember(string id, MailMessage message)
    {
        if (_parsed.Count >= 24) _parsed.Remove(_parsed.First().Key);
        return _parsed[id] = message;
    }

    private FileStream OpenMessage(MailStoreEntry entry)
    {
        var stream = new FileStream(MessagePath(entry.Item.Id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, useAsync: true);
        if (stream.Length == entry.Size) return stream;
        stream.Dispose();
        throw new InvalidDataException("本地 EML 长度已发生变化。");
    }

    private string MessagePath(string id) => IsId(id) ? Path.Combine(_messages, id + ".eml") : throw new ArgumentException("本地邮件标识无效。", nameof(id));
    private static bool IsId(string? id) => id is { Length: 64 } && id.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static MailStoreEntry Find(MailStoreState state, string id) => state.Messages.FirstOrDefault(entry => entry.Item.Id == id)
        ?? throw new KeyNotFoundException("本地邮件不存在。");
    private static MailDraft FindDraft(MailStoreState state, Guid id) => state.Drafts.FirstOrDefault(draft => draft.Id == id)
        ?? throw new KeyNotFoundException("本地草稿不存在。");
    private static MailWorkspaceSnapshot Snapshot(MailStoreState state) => new(state.Revision, state.Messages.Select(entry => entry.Item).ToImmutableArray(),
        state.Drafts.OrderByDescending(draft => draft.ModifiedAt).ToImmutableArray());
    private static void CheckRevision(long? expected, long observed) { if (expected is { } value && value != observed) throw new MailRevisionException(value, observed); }
    private static long Next(long revision) => checked(revision + 1);

    private static bool Matches(MailMessage message, MailSearchQuery query)
    {
        bool Sender(string? term) => message.From.Any(address => Contains(address.Name, term) || Contains(address.Address, term));
        bool Attachment(string? term) => message.Attachments.Any(part => Contains(part.Name, term) || Contains(part.MediaType, term));
        return (string.IsNullOrWhiteSpace(query.Sender) || Sender(query.Sender)) && Contains(message.Subject, query.Subject) &&
            (string.IsNullOrWhiteSpace(query.Attachment) || Attachment(query.Attachment)) &&
            (query.From is null || message.Date >= query.From) && (query.Through is null || message.Date <= query.Through) &&
            (string.IsNullOrWhiteSpace(query.Text) || Contains(message.Subject, query.Text) || Sender(query.Text) ||
                Contains(message.Body, query.Text) || Attachment(query.Text));

        static bool Contains(string haystack, string? needle) => string.IsNullOrWhiteSpace(needle) || haystack.Contains(needle.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> ThreadKeys(MailMessage message) => message.References.Append(message.InReplyTo).Append(message.MessageId)
        .OfType<string>().Where(key => !string.IsNullOrWhiteSpace(key));

    private static void ValidateCategories(ImmutableArray<string> categories)
    {
        if (categories.IsDefault || categories.Length > 12 || categories.Any(label => string.IsNullOrWhiteSpace(label) || label.Length > 40 || label.Any(char.IsControl)) ||
            categories.Distinct(StringComparer.OrdinalIgnoreCase).Count() != categories.Length) throw new InvalidDataException("邮件类别的名称或数量无效。");
    }

    internal static void ValidateDraft(MailDraft draft)
    {
        if (draft.Id == Guid.Empty || draft.Revision < 1 || draft.Body is null || draft.Body.Length > MailMime.MaximumBodyCharacters ||
            new[] { draft.From, draft.To, draft.Cc, draft.Bcc, draft.Subject }.Any(field => field is null || field.Length > 4096 || field.Any(char.IsControl)))
            throw new InvalidDataException("邮件草稿字段或容量无效。");
    }
}

internal sealed record MailStoreEntry(MailItem Item, int Size, string? Digest = null, RemoteMailReference? Remote = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailRuleReceipt? RuleReceipt { get; init; }
}
internal sealed record MailStoreState(int Schema, long Revision, ImmutableArray<MailStoreEntry> Messages, ImmutableArray<MailDraft> Drafts)
{
    public ImmutableArray<MailAccount> Accounts { get; init; } = [];
    public long RuleRevision { get; init; }
    public ImmutableArray<MailRule> Rules { get; init; } = [];
    public ImmutableArray<MailRuleDeployment> Deployments { get; init; } = [];
    public ImmutableArray<MailOutboxEntry> Outbox { get; init; } = [];
    public ImmutableArray<MailInboxCursor> InboxCursors { get; init; } = [];
    public ImmutableArray<MailOutboxItem> RecordedSubmissions { get; init; } = [];
}

[JsonSerializable(typeof(MailStoreState))]
internal partial class MailStoreJson : JsonSerializerContext;
