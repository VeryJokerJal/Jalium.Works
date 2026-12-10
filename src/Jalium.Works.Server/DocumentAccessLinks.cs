using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal const int MaximumAccessLinks = 32;
    private const int PasswordRounds = 600_000;
    private const int TicketPayloadBytes = 89;
    private const int TicketSignatureBytes = 32;
    private const int SignedTicketBytes = TicketPayloadBytes + TicketSignatureBytes;
    private const int CapacityTicketBytes = SignedTicketBytes + 16;
    private static readonly TimeSpan MaximumLinkLifetime = TimeSpan.FromDays(90);
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(45);
    private readonly byte[] _linkSigningKey = RandomNumberGenerator.GetBytes(32);
    private readonly SemaphoreSlim _passwordWork = new(2, 2);

    internal async Task<RemoteCreatedLink> CreateLinkAsync(ServicePrincipal caller, Guid id, RemoteLinkOptions request,
        CancellationToken token, Action<long>? observe = null)
    {
        var now = DateTimeOffset.UtcNow;
        ValidateLinkOptions(caller, request, now);
        var planned = await Locked(async () =>
        {
            var (_, grant) = await RequireDocumentLinkManager(caller, id, token);
            CheckLinkLimits(grant, request);
            return grant;
        }, token);

        var (entry, key) = await CreateAccessLinkAsync(caller.TenantId, id, request, now, token);
        return await Locked(async () =>
        {
            var (record, grant) = await RequireDocumentLinkManager(caller, id, token);
            observe?.Invoke(record.Current.Revision);
            if (record.Kind == DocumentKind.Pdf && request.Access == RemoteLinkAccess.Edit)
                throw Invalid("PDF 链接支持查看和批注。");
            var link = BindDelegation(entry, planned, grant);
            await Commit(record with { Links = AddAccessLink(record.Links, link) }, null, token);
            return new RemoteCreatedLink(link.Public, key);
        }, token);
    }

    private void ValidateLinkOptions(ServicePrincipal caller, RemoteLinkOptions request, DateTimeOffset now)
    {
        if (!Enum.IsDefined(request.Audience) || !Enum.IsDefined(request.Access) || request.ExpiresAt <= now ||
            request.ExpiresAt > now + MaximumLinkLifetime || (request.Audience == RemoteLinkAudience.Person) != request.SubjectId.HasValue ||
            request.SubjectId is { } subject && !_configuration.ContainsSubject(caller.TenantId, subject) ||
            request.Password is not null && !ValidPassword(request.Password))
            throw Invalid("请检查共享对象、权限、密码及有效期。有效期最长为 90 天。");
    }

    private async Task<(ArchiveLink Entry, string Key)> CreateAccessLinkAsync(Guid tenant, Guid id,
        RemoteLinkOptions request, DateTimeOffset now, CancellationToken token)
    {
        string? salt = null, hash = null;
        if (request.Password is { } password)
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(16);
            salt = Convert.ToBase64String(bytes);
            hash = await DeriveLinkPasswordAsync(password, bytes, token);
        }
        var publicLink = new RemoteAccessLink(Guid.NewGuid(), request.Audience, request.Access, now,
            request.ExpiresAt.ToUniversalTime(), request.CanDownload, request.SubjectId, hash is not null);
        var identity = new LinkIdentity(tenant, id, publicLink.Id);
        byte[] key = new byte[80];
        WriteIdentity(identity, key);
        RandomNumberGenerator.Fill(key.AsSpan(48));
        string encoded = Base64Url.EncodeToString(key);
        var entry = new ArchiveLink(publicLink, Convert.ToHexString(SHA256.HashData(key.AsSpan(48))), salt, hash);
        CryptographicOperations.ZeroMemory(key);

        return (entry, encoded);
    }

    private static ImmutableDictionary<Guid, ArchiveLink> AddAccessLink(ImmutableDictionary<Guid, ArchiveLink> saved, ArchiveLink entry)
    {
        var current = DateTimeOffset.UtcNow;
        if (entry.Public.ExpiresAt <= current) throw Invalid("链接有效期已结束。");
        var active = saved.RemoveRange(saved.Where(item => item.Value.Public.ExpiresAt <= current).Select(item => item.Key));
        if (active.Count >= MaximumAccessLinks) throw Limit("有效共享链接已达到数量上限。");
        return active.Add(entry.Public.Id, entry);
    }

    internal Task<RemoteDocumentLinks> ListLinksAsync(ServicePrincipal caller, Guid id, CancellationToken token,
        Action<long>? observe = null) => Locked(async () =>
    {
        var (record, grant) = await RequireDocumentLinkManager(caller, id, token);
        observe?.Invoke(record.Current.Revision);
        return new RemoteDocumentLinks([.. record.Links.Values.Where(entry => CanManageLink(grant, entry))
            .Select(entry => entry.Public).OrderByDescending(entry => entry.CreatedAt)]);
    }, token);

    internal Task<bool> RevokeLinkAsync(ServicePrincipal caller, Guid id, Guid link, CancellationToken token,
        Action<long>? observe = null) => Locked(async () =>
    {
        var (record, grant) = await RequireDocumentLinkManager(caller, id, token);
        observe?.Invoke(record.Current.Revision);
        if (!record.Links.TryGetValue(link, out var entry) || !CanManageLink(grant, entry)) return false;
        await Commit(record with { Links = record.Links.Remove(link) }, null, token);
        return true;
    }, token);

    internal async Task<(RemoteLinkGrant Grant, LinkTicket Ticket)> UnlockLinkAsync(ServicePrincipal? caller, RemoteLinkUnlock request,
        CancellationToken token)
    {
        var (identity, digest) = ReadAccessKey(request.Key);
        Guid actor = LinkActor(caller, identity);
        var entry = await Locked(async () =>
        {
            var (_, stored) = await FindActiveLink(identity, actor, token);
            RequireMatchingAccessKey(stored, digest);
            return stored;
        }, token);
        await RequireLinkPasswordAsync(entry, request.Password, token);
        return await Locked(async () =>
        {
            var (record, stored) = await FindActiveLink(identity, actor, token);
            var ticket = await AdmitSharedAsync(record, stored, new(identity, actor, LinkSessionExpiry(stored)),
                request.SessionId, token);
            return (CreateDocumentGrant(record, stored, ticket), ticket);
        }, token);
    }

    private static (LinkIdentity Identity, byte[] Digest) ReadAccessKey(string key)
    {
        if (!TryDecode(key, 80, out var bytes)) throw LinkUnavailable();
        var identity = ReadIdentity(bytes);
        byte[] digest = SHA256.HashData(bytes.AsSpan(48));
        CryptographicOperations.ZeroMemory(bytes);
        return (identity, digest);
    }

    private static Guid LinkActor(ServicePrincipal? caller, LinkIdentity identity) =>
        caller?.TenantId == identity.Tenant ? caller.SubjectId : identity.Link;

    private static void RequireMatchingAccessKey(ArchiveLink stored, byte[] digest)
    {
        if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(stored.KeyHash))) throw LinkUnavailable();
    }

    private async Task RequireLinkPasswordAsync(ArchiveLink stored, string? password, CancellationToken token)
    {
        if (!stored.Public.HasPassword) return;
        if (!ValidPassword(password) || !CryptographicOperations.FixedTimeEquals(
            Convert.FromBase64String(await DeriveLinkPasswordAsync(password!, Convert.FromBase64String(stored.PasswordSalt!), token)),
            Convert.FromBase64String(stored.PasswordHash!)))
            throw Error(401, "SHARE_PASSWORD_REQUIRED", "请输入正确的共享链接密码。", "向链接所有者确认密码。");
    }

    private static DateTimeOffset LinkSessionExpiry(ArchiveLink stored)
    {
        var limit = DateTimeOffset.UtcNow + TicketLifetime;
        return limit < stored.Public.ExpiresAt ? limit : stored.Public.ExpiresAt;
    }

    internal LinkTicket ReadLinkTicket(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            (!TryDecode(header.Parameter, SignedTicketBytes, out var bytes) &&
             !TryDecode(header.Parameter, CapacityTicketBytes, out bytes)) ||
            !CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_linkSigningKey, bytes.AsSpan(0, bytes.Length - TicketSignatureBytes)),
                bytes.AsSpan(bytes.Length - TicketSignatureBytes)))
            throw Error(401, "SHARE_SESSION_REQUIRED", "请重新打开共享链接。", "获取新的链接会话。");
        long seconds = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64));
        if (seconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw Error(401, "SHARE_SESSION_EXPIRED", "共享会话已到期。", "重新打开链接后继续。");
        var file = new Guid(bytes.AsSpan(73, 16));
        Guid? capacityId = bytes.Length == CapacityTicketBytes ? new Guid(bytes.AsSpan(TicketPayloadBytes, 16)) : null;
        return new(ReadIdentity(bytes), new Guid(bytes.AsSpan(48, 16)), DateTimeOffset.FromUnixTimeSeconds(seconds),
            IsFolderGrant: bytes[72] == 1, FolderFileId: file == Guid.Empty ? null : file, CapacityId: capacityId);
    }

    internal Task<RemoteSharedDocument> GetSharedAsync(LinkTicket ticket, CancellationToken token) => Locked(async () =>
    {
        var (record, link) = await RequireLink(ticket, token);
        return DescribeLink(record, link, ticket);
    }, token);

    internal Task<(string Path, RemoteDocumentVersion Version, DocumentKind Kind, RemoteLinkAccess Access)> SharedArtifactAsync(LinkTicket ticket, bool download,
        CancellationToken token) => Locked(async () =>
    {
        var (record, link) = await RequireLink(ticket, token);
        if (download && !link.Public.CanDownload) throw LinkForbidden("此链接未授予文件下载权限。");
        string path = Blob(record, record.Current.Sha256);
        if (!File.Exists(path)) throw Error(410, "ARTIFACT_MISSING", "当前版本的制品已不可用。", "联系文档所有者。");
        return (path, record.Current, record.Kind, link.Public.Access);
    }, token);

    internal async Task<Stream> OpenSharedPdfPreviewAsync(LinkTicket ticket, string path, RemoteDocumentVersion version,
        bool showReviewMarks, CancellationToken token)
    {
        string work = await BeginWork(token);
        try
        {
            await using var session = await OpenAsync(path, version.Name, true, token);
            if (session.GetSnapshot().Document is not PdfDocument pdf)
                throw Invalid("共享版本不是 PDF 文档。");
            PdfDocument preview;
            try { preview = await PdfPageComposer.CreatePagePreviewAsync(pdf, token); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                throw Error(422, "SHARE_PREVIEW_UNSUPPORTED", "无法生成此 PDF 的页面预览。", "联系文档所有者获取兼容的预览版本。");
            }
            if (showReviewMarks)
            {
                try { preview = await PdfAnnotationFile.BuildReviewPreviewAsync(pdf, preview, token); }
                catch (Exception failure) when (failure is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    // Keep the authorized page-only rendition when a legacy annotation cannot be redrawn.
                }
            }
            return await Locked(async () =>
            {
                var (record, _) = await RequireLink(ticket, token);
                RequireRevision(record, version.Revision);
                return (Stream)new MemoryStream(ImmutableCollectionsMarshal.AsArray(preview.Bytes)!, writable: false);
            }, token);
        }
        finally { EndWork(work); }
    }

    internal Task<RemoteDocumentVersion> ApplySharedAsync(LinkTicket ticket, RemoteApplyRequest request, CancellationToken token) =>
        ApplyCoreAsync(ticket.Principal, ticket.ResourceId, request, async () =>
        {
            var (record, link) = await RequireLink(ticket, token);
            if (link.Public.Access == RemoteLinkAccess.Edit) return (record, false);
            if (record.Kind != DocumentKind.Pdf && link.Public.Access == RemoteLinkAccess.Comment && request.Edits.All(IsLinkComment))
                return (record, true);
            throw LinkForbidden("此链接未授予这些编辑命令的权限。");
        }, token, ticket);

    internal async Task<Stream> OpenSharedEditingAsync(LinkTicket ticket, long revision, bool workbookCoordinates, CancellationToken token)
    {
        var initial = await Locked(async () =>
        {
            var record = await RequireSharedEditor(ticket, token);
            RequireRevision(record, revision);
            return record;
        }, token);
        var before = initial.Current;
        string temporary = await BeginWork(token);
        bool leased = false;
        try
        {
            await using var session = await OpenAsync(Blob(initial, before.Sha256), before.Name, true, token);
            var document = session.GetSnapshot().Document;
            if (document is WorkbookDocument book)
                document = workbookCoordinates ? EditingModel(book, before) : book with { Coordinates = null };
            await using var editCopy = WorksSdk.FromDocument(document);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, FileOptions.Asynchronous))
                await editCopy.SaveCopyAsync(output, DocumentFormat.Works, allowLoss: false, token);

            if (new FileInfo(temporary).Length > ConversionQueue.MaximumInputBytes)
                throw Limit("编辑副本超过文件大小预算。");
            return await Locked(async () =>
            {
                var current = await RequireSharedEditor(ticket, token);
                RequireRevision(current, revision);
                Stream stream = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65_536,
                    FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                leased = true;
                return stream;
            }, token);
        }
        finally
        {
            if (leased) _work.Release();
            else EndWork(temporary);
        }
    }

    internal async Task<RemoteDocumentVersion> SubmitSharedEditingAsync(LinkTicket ticket, long baseline, Guid key, Stream input, CancellationToken token)
    {
        if (baseline < 0 || key == Guid.Empty) throw Invalid("共享提交需要有效的基线修订和幂等键。");
        _ = await Locked(() => RequireSharedEditor(ticket, token), token);
        string temporary = await BeginWork(token);
        try
        {
            string digest = await ConversionQueue.WriteInput(input, temporary, token);
            string signature = $"shared-snapshot:{ticket.Identity.Link:N}:{baseline}:{digest}";
            var initial = await Locked(async () =>
            {
                var record = await RequireSharedEditor(ticket, token);
                if (Replay(record, ticket.Principal, key, signature) is { } replay) return (Record: record, Replay: replay);
                RequireRevision(record, baseline);
                await RequirePresentationWriteAsync(record, ticket.Subject, key, ticket, token);
                return (Record: record, Replay: (RemoteDocumentVersion?)null);
            }, token);
            if (initial.Replay is { } prior) return prior;

            var before = initial.Record.Current;
            string name = Path.GetFileNameWithoutExtension(initial.Record.Name) + ".jwork";
            await using var verified = await OpenAsync(temporary, name, true, token);
            if (verified.SourceFormat != DocumentFormat.Works || verified.Kind != initial.Record.Kind || verified.DocumentId != before.ModelId)
                throw Invalid("共享修订需要从当前文档的编辑副本生成。");

            return await Locked(async () =>
            {
                var record = await RequireSharedEditor(ticket, token);
                if (Replay(record, ticket.Principal, key, signature) is { } replay) return replay;
                RequireRevision(record, baseline);
                var version = new RemoteDocumentVersion(baseline + 1, name, before.ModelId, DateTimeOffset.UtcNow,
                    ticket.Subject, digest, new FileInfo(temporary).Length, DocumentFormat.Works, Targets: []);
                await Append(record, version, key, signature, temporary, token, ticket);
                return version;
            }, token);
        }
        finally { EndWork(temporary); }
    }

    private async Task<ArchiveDocument> RequireSharedEditor(LinkTicket ticket, CancellationToken token)
    {
        var (record, link) = await RequireLink(ticket, token);
        if (link.Public.Access != RemoteLinkAccess.Edit) throw LinkForbidden("此链接未授予编辑权限。");
        return record;
    }

    private async Task<(ArchiveDocument Record, ArchiveLink Link)> FindActiveLink(LinkIdentity identity, Guid actor, CancellationToken token)
    {
        var record = await ReadAsync(identity.Tenant, identity.TargetId, token);
        if (record is null || ActiveDirectLink(record, identity, actor, DateTimeOffset.UtcNow) is not { } link ||
            await IsFileTrashedAsync(identity.Tenant, identity.TargetId, token))
            throw LinkUnavailable();
        return (record, link);
    }

    private ArchiveLink? ActiveDirectLink(ArchiveDocument record, LinkIdentity identity, Guid actor, DateTimeOffset now) =>
        record.Tenant == identity.Tenant && record.Id == identity.TargetId &&
        record.Links.TryGetValue(identity.Link, out var link) &&
        link.Public.ExpiresAt > now && LinkDelegationIsLive(identity.Tenant, link, record.LinkDelegations) &&
        MatchesAudience(link.Public, identity, actor) ? link : null;

    private async Task<(ArchiveDocument Record, ArchiveLink Link)> RequireLink(LinkTicket ticket, CancellationToken token)
    {
        RequireLiveTicket(ticket);
        var (record, link) = ticket.IsFolderGrant
            ? await RequireFolderFileAsync(ticket, token)
            : await FindActiveLink(ticket.Identity, ticket.Subject, token);
        return (record, ApplySharedAdmission(record, link, ticket));
    }

    private static void RequireLiveTicket(LinkTicket ticket)
    {
        if (ticket.ExpiresAt <= DateTimeOffset.UtcNow)
            throw Error(401, "SHARE_SESSION_EXPIRED", "共享会话已到期。", "重新打开链接后继续。");
    }

    private bool MatchesAudience(RemoteAccessLink link, LinkIdentity identity, Guid actor) => link.Audience switch
    {
        RemoteLinkAudience.Person => actor != identity.Link && link.SubjectId == actor && _configuration.ContainsSubject(identity.Tenant, actor),
        RemoteLinkAudience.Organization => actor != identity.Link && _configuration.ContainsSubject(identity.Tenant, actor),
        RemoteLinkAudience.Anyone => true,
        _ => false
    };

    private static bool IsLinkComment(DocumentEdit edit) =>
        edit is AddTextComment or ReplyToTextComment or AddSlideComment or ReplyToSlideComment or SetWorksheetCommentThread;

    private static void RequireAppendOnlyComments(OfficeDocument document, ImmutableArray<DocumentEdit> edits)
    {
        var cells = new HashSet<(Guid Sheet, CellAddress Address)>();
        foreach (var edit in edits.OfType<SetWorksheetCommentThread>())
        {
            if (document is not WorkbookDocument workbook ||
                workbook.Sheets.FirstOrDefault(sheet => sheet.Id == edit.SheetId) is not { } worksheet ||
                !cells.Add((edit.SheetId, edit.Address)) ||
                edit.Thread is not { Root: not null, Replies.IsDefault: false } thread ||
                !IsWorksheetCommentAppend(worksheet.CommentThreads.GetValueOrDefault(edit.Address), thread, edit.NewPeople))
                throw LinkForbidden("评论链接仅允许在单元格新建批注或追加回复。");
        }
    }

    private static bool IsWorksheetCommentAppend(WorksheetCommentThread? previous, WorksheetCommentThread thread,
        ImmutableArray<WorksheetCommentPerson> newPeople)
    {
        WorksheetCommentMessage added;
        if (previous is null)
        {
            if (!thread.Replies.IsEmpty) return false;
            added = thread.Root;
        }
        else
        {
            if (thread.Replies.Length != previous.Replies.Length + 1 || !SameMessage(previous.Root, thread.Root))
                return false;
            for (int index = 0; index < previous.Replies.Length; index++)
                if (!SameMessage(previous.Replies[index], thread.Replies[index])) return false;
            added = thread.Replies[^1];
        }
        return added is { Resolved: false } &&
            (newPeople.IsDefaultOrEmpty ||
             newPeople.Length == 1 && newPeople[0] is { UserId: null, ProviderId: null } person && person.Id == added.PersonId);
    }

    private static bool SameMessage(WorksheetCommentMessage saved, WorksheetCommentMessage? submitted) =>
        submitted is not null && (saved with { Mentions = [] }) == (submitted with { Mentions = [] }) &&
        saved.Mentions.AsSpan().SequenceEqual(submitted.Mentions.AsSpan());

    private async Task<string> DeriveLinkPasswordAsync(string password, byte[] salt, CancellationToken token)
    {
        if (!await _passwordWork.WaitAsync(0, token))
            throw Error(429, "SHARE_AUTH_BUSY", "共享链接认证繁忙。", "稍后重试。", true);
        try { return Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordRounds, HashAlgorithmName.SHA256, 32)); }
        finally { _passwordWork.Release(); }
    }

    private string Sign(LinkTicket ticket)
    {
        Span<byte> bytes = stackalloc byte[ticket.CapacityId.HasValue ? CapacityTicketBytes : SignedTicketBytes];
        WriteIdentity(ticket.Identity, bytes);
        ticket.Subject.TryWriteBytes(bytes[48..64]);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[64..72], ticket.ExpiresAt.ToUnixTimeSeconds());
        bytes[72] = ticket.IsFolderGrant ? (byte)1 : (byte)0;
        ticket.FolderFileId.GetValueOrDefault().TryWriteBytes(bytes[73..TicketPayloadBytes]);
        int payloadLength = bytes.Length - TicketSignatureBytes;
        if (ticket.CapacityId is { } capacityId) capacityId.TryWriteBytes(bytes[TicketPayloadBytes..payloadLength]);
        HMACSHA256.HashData(_linkSigningKey, bytes[..payloadLength], bytes[payloadLength..]);
        return Base64Url.EncodeToString(bytes);
    }

    private static void WriteIdentity(LinkIdentity identity, Span<byte> bytes)
    {
        identity.Tenant.TryWriteBytes(bytes[..16]);
        identity.TargetId.TryWriteBytes(bytes[16..32]);
        identity.Link.TryWriteBytes(bytes[32..48]);
    }

    private static LinkIdentity ReadIdentity(ReadOnlySpan<byte> bytes) => new(new Guid(bytes[..16]), new Guid(bytes[16..32]), new Guid(bytes[32..48]));
    private static bool TryDecode(string? value, int size, out byte[] bytes)
    {
        bytes = [];
        if (value is null || value.Length != (size * 8 + 5) / 6 ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-'))) return false;
        try { bytes = Base64Url.DecodeFromChars(value); return bytes.Length == size; }
        catch (FormatException) { return false; }
    }

    private static bool ValidPassword(string? password) => password is { Length: > 0 and <= 256 } && !password.Any(char.IsControl);

    internal static bool ValidStoredLink(Guid key, ArchiveLink? value) => key != Guid.Empty &&
        value is { Public: { } link } && link.Id == key && Enum.IsDefined(link.Audience) && Enum.IsDefined(link.Access) &&
        (link.Audience == RemoteLinkAudience.Person) == link.SubjectId.HasValue && link.SubjectId != Guid.Empty &&
        link.ExpiresAt > link.CreatedAt && IsDigest(value.KeyHash) &&
        value.DelegationId.HasValue == link.DelegatedBy.HasValue && value.DelegationId != Guid.Empty && link.DelegatedBy != Guid.Empty &&
        (link.HasPassword ? IsBase64(value.PasswordSalt, 16) && IsBase64(value.PasswordHash, 32)
            : value.PasswordSalt is null && value.PasswordHash is null);

    private static bool IsBase64(string? value, int length)
    {
        Span<byte> buffer = stackalloc byte[32];
        return value is not null && Convert.TryFromBase64String(value, buffer, out int written) && written == length;
    }

    private RemoteSharedDocument DescribeLink(ArchiveDocument record, ArchiveLink link, LinkTicket ticket) =>
        new(record.Id, record.Name, record.Kind, link.Public.Access, link.Public.CanDownload, record.Current)
        {
            SupportsWordReconciliation = record.Kind == DocumentKind.Text && link.Public.Access == RemoteLinkAccess.Edit,
            SupportsWorkbookReconciliation = record.Kind == DocumentKind.Workbook && link.Public.Access == RemoteLinkAccess.Edit,
            SupportsPresentationReconciliation = record.Kind == DocumentKind.Presentation && link.Public.Access == RemoteLinkAccess.Edit,
            Capacity = _configuration.SharedCapacityFor(record.Kind) is { } policy &&
                FindSharedAdmission(record, ticket, DateTimeOffset.UtcNow) is { } seat
                ? new(seat.RequestedAccess, policy.IdleSeconds) : null
        };

    private RemoteLinkGrant CreateDocumentGrant(ArchiveDocument record, ArchiveLink link, LinkTicket ticket)
    {
        var admitted = ApplySharedAdmission(record, link, ticket);
        Guid? scope = null;
        if (admitted.Public.Access == RemoteLinkAccess.Edit)
        {
            Span<byte> identity = stackalloc byte[80];
            ticket.Identity.Tenant.TryWriteBytes(identity);
            ticket.Identity.TargetId.TryWriteBytes(identity[16..]);
            ticket.Identity.Link.TryWriteBytes(identity[32..]);
            ticket.ResourceId.TryWriteBytes(identity[48..]);
            ticket.Subject.TryWriteBytes(identity[64..]);
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(identity, digest);
            scope = new Guid(digest[..16]);
        }
        return new(DescribeLink(record, admitted, ticket), ticket.ExpiresAt, Sign(ticket), scope);
    }

    private static JobFailure LinkUnavailable() =>
        Error(404, "SHARE_UNAVAILABLE", "共享链接不可用。", "检查当前账户或请文件所有者提供有效链接。");
    private static JobFailure LinkForbidden(string message) => Error(403, "SHARE_PERMISSION_DENIED", message, "请文件所有者检查链接权限。");

    internal sealed record ArchiveLink(RemoteAccessLink Public, string KeyHash, string? PasswordSalt, string? PasswordHash,
        Guid? DelegationId = null);
    internal readonly record struct LinkIdentity(Guid Tenant, Guid TargetId, Guid Link);
    internal sealed record LinkTicket(LinkIdentity Identity, Guid Subject, DateTimeOffset ExpiresAt,
        bool IsFolderGrant = false, Guid? FolderFileId = null, Guid? CapacityId = null)
    {
        internal ServicePrincipal Principal => new(Identity.Tenant, Subject);
        internal Guid ResourceId => FolderFileId ?? Identity.TargetId;
    }
}
