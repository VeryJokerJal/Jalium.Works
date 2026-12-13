using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int PresenceSeconds = 15;
    private const int PresenceRoomLimit = 256;
    private const int PresenceParticipantLimit = 64;
    private readonly Dictionary<(Guid Tenant, Guid Document), Dictionary<Guid, PresenceLease>> _presenceRooms = [];
    private DateTimeOffset _nextPresenceSweep;

    internal Task<RemotePresenceSnapshot> ReadPresenceAsync(ServicePrincipal caller, Guid document, LinkTicket? ticket,
        CancellationToken token) => Locked(async () =>
    {
        var context = await OpenPresenceAsync(caller, document, ticket, token);
        return PresenceSnapshot(context, null);
    }, token);

    internal Task<RemotePresenceSnapshot> PulsePresenceAsync(ServicePrincipal caller, Guid document, LinkTicket? ticket,
        RemotePresencePulse pulse, CancellationToken token) => Locked(async () =>
    {
        var context = await OpenPresenceAsync(caller, document, ticket, token);
        ValidatePresence(pulse, context);

        var room = context.Room;
        var lease = room?.GetValueOrDefault(pulse.ConnectionId);
        if (lease is not null && !lease.Authority.Matches(caller, ticket)) throw PresenceExpired();
        if (lease is null && pulse.Sequence != 0) throw PresenceExpired();
        if (lease is not null && pulse.Sequence <= lease.Sequence)
            return PresenceSnapshot(context, lease.Participant.Id);

        if (room is null)
        {
            if (_presenceRooms.Count >= PresenceRoomLimit) throw PresenceFull();
            room = [];
            _presenceRooms.Add((caller.TenantId, document), room);
            context = context with { Room = room };
        }
        if (lease is null && room.Count >= PresenceParticipantLimit) throw PresenceFull();
        Guid participant = lease?.Participant.Id ?? Guid.NewGuid();
        var mode = context.Access == RemoteLinkAccess.View ? RemotePresenceMode.Watching : pulse.Mode;
        var location = mode == RemotePresenceMode.Active && pulse.Revision == context.Record.Current.Revision ? pulse.Location : null;
        var label = lease?.Participant.Label ?? (ticket is { } link && link.Subject == link.Identity.Link ? "访客 " : "协作者 ") + participant.ToString("N")[..5].ToUpperInvariant();
        var state = new RemotePresenceParticipant(participant, label, participant.ToByteArray()[15] % 6, mode, context.Access,
            location is null ? null : pulse.Revision, location);
        room[pulse.ConnectionId] = new(new(caller, ticket), pulse.Sequence, context.Now.AddSeconds(PresenceSeconds), state);
        return PresenceSnapshot(context, participant);
    }, token);

    internal Task LeavePresenceAsync(ServicePrincipal caller, Guid document, LinkTicket? ticket, Guid connection,
        CancellationToken token) => Locked(async () =>
    {
        var context = await OpenPresenceAsync(caller, document, ticket, token);
        if (context.Room is { } room && room.TryGetValue(connection, out var lease) && lease.Authority.Matches(caller, ticket))
        {
            room.Remove(connection);
            if (room.Count == 0) _presenceRooms.Remove((caller.TenantId, document));
        }
        return true;
    }, token);

    private async Task<PresenceContext> OpenPresenceAsync(ServicePrincipal caller, Guid document, LinkTicket? ticket,
        CancellationToken token)
    {
        ArchiveDocument record;
        RemoteLinkAccess access;
        if (ticket is not null)
        {
            var authorization = await RequireLink(ticket, token);
            record = authorization.Record;
            access = authorization.Link.Public.Access;
        }
        else
        {
            var authorization = await Authorize(caller, document, RemoteDocumentRole.Reader, token);
            record = authorization.Record;
            access = AccessFor(authorization.Role);
        }

        var now = DateTimeOffset.UtcNow;
        if (now >= _nextPresenceSweep)
        {
            foreach (var key in _presenceRooms.Keys.ToArray())
            {
                var entries = _presenceRooms[key];
                foreach (var id in entries.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                    entries.Remove(id);
                if (entries.Count == 0) _presenceRooms.Remove(key);
            }
            _nextPresenceSweep = now.AddSeconds(1);
        }

        var roomKey = (caller.TenantId, document);
        var room = _presenceRooms.GetValueOrDefault(roomKey);
        if (room is not null)
        {
            var fileSpace = room.Values.Any(lease => lease.Authority.Ticket is { IsFolderGrant: true })
                ? await ReadFileSpaceAsync(caller.TenantId, token) : null;
            foreach (var (id, lease) in room.ToArray())
            {
                var available = PresenceAccess(record, fileSpace, lease.Authority, now);
                if (available is { } allowed && lease.Authority.Ticket is { } shared)
                    available = SharedAdmissionAccess(record, shared, allowed, now);
                if (lease.ExpiresAt <= now || available is null)
                    room.Remove(id);
                else if (available != lease.Participant.Access)
                    room[id] = lease with { Participant = lease.Participant with
                    {
                        Access = available.Value, Mode = RemotePresenceMode.Watching, Location = null, Revision = null
                    } };
            }
            if (room.Count == 0)
            {
                _presenceRooms.Remove(roomKey);
                room = null;
            }
        }
        return new(record, room, now, access);
    }

    private RemoteLinkAccess? PresenceAccess(ArchiveDocument record, FileSpaceState? space, PresenceAuthority authority,
        DateTimeOffset now)
    {
        if (authority.Ticket is not { } ticket)
        {
            if (!_configuration.ContainsSubject(authority.Caller.TenantId, authority.Caller.SubjectId)) return null;
            return RoleFor(record, authority.Caller) is { } role ? AccessFor(role) : null;
        }

        if (ticket.ExpiresAt <= now || ticket.ResourceId != record.Id ||
            ticket.DeviceId is { } device && !_configuration.Devices.IsActive(device) ||
            ticket.Subject != ticket.Identity.Link && !_configuration.ContainsSubject(record.Tenant, ticket.Subject)) return null;
        if (!ticket.IsFolderGrant)
            return ActiveDirectLink(record, ticket.Identity, ticket.Subject, now)?.Public.Access;

        var folder = space is null ? null : ActiveFolderLink(space, ticket.Identity, ticket.Subject, now);
        if (folder is null || folder.Folder.Owner != record.Owner) return null;
        var place = Placement(folder.State, record.Id);
        if (place.TrashedAt.HasValue || !IsInSharedFolder(folder, place.FolderId)) return null;
        return FolderDocumentAccess(record.Kind, folder.Link.Public.Access);
    }

    private static RemoteLinkAccess AccessFor(RemoteDocumentRole role) =>
        role == RemoteDocumentRole.Reader ? RemoteLinkAccess.View : RemoteLinkAccess.Edit;

    private static RemotePresenceSnapshot PresenceSnapshot(PresenceContext context, Guid? self) =>
        new(context.Record.Current.Revision, self, PresenceSeconds,
            context.Room is null ? [] : [.. context.Room.Values.Select(lease => lease.Participant)
                .Select(peer => peer.Revision == context.Record.Current.Revision ? peer : peer with { Location = null, Revision = null })
                .OrderBy(peer => peer.Mode).ThenBy(peer => peer.Id)]);

    private static void ValidatePresence(RemotePresencePulse pulse, PresenceContext context)
    {
        if (pulse.ConnectionId == Guid.Empty || pulse.Sequence < 0 || pulse.Revision < 0 || !Enum.IsDefined(pulse.Mode))
            throw Invalid("协作会话标识或序号无效。");
        if (pulse.Location is null) return;
        if (context.Access == RemoteLinkAccess.View)
            throw LinkForbidden("观看模式不能发布光标或选区。");
        if (pulse.Mode != RemotePresenceMode.Active || pulse.Revision is null || !ValidLocation(context.Record.Kind, pulse.Location))
            throw Invalid("请使用当前文档类型的逻辑选区和修订。");
    }

    private static bool ValidLocation(DocumentKind kind, RemotePresenceLocation location) => location switch
    {
        RemoteTextPresence text when kind == DocumentKind.Text => text.StartParagraph != Guid.Empty &&
            text.EndParagraph != Guid.Empty && text.CaretParagraph != Guid.Empty && TextOffset(text.StartOffset) &&
            TextOffset(text.EndOffset) && TextOffset(text.CaretOffset) &&
            (text.CaretParagraph == text.StartParagraph && text.CaretOffset == text.StartOffset ||
             text.CaretParagraph == text.EndParagraph && text.CaretOffset == text.EndOffset) &&
            (text.StartParagraph != text.EndParagraph || text.StartOffset <= text.EndOffset),
        RemoteCellPresence cells when kind == DocumentKind.Workbook => cells.SheetId != Guid.Empty && cells.HasValidBounds(),
        RemoteSlidePresence slide when kind == DocumentKind.Presentation => slide.SlideId != Guid.Empty &&
            !slide.ObjectIds.IsDefault && slide.ObjectIds.Length <= 24 && slide.ObjectIds.All(id => id != Guid.Empty) &&
            slide.ObjectIds.Distinct().Count() == slide.ObjectIds.Length,
        RemotePagePresence page when kind == DocumentKind.Pdf => page.PageNumber is > 0 and <= 100_000,
        _ => false
    };

    private static bool TextOffset(int offset) => offset is >= 0 and <= 96 * 1024 * 1024;

    private static JobFailure PresenceExpired() => Error(410, "PRESENCE_EXPIRED", "协作会话已结束。", "重新加入协作。", true);
    private static JobFailure PresenceFull() => Error(429, "PRESENCE_FULL", "当前协作会话已满。", "稍后重试或加入其他文档。", true);

    private sealed record PresenceContext(ArchiveDocument Record, Dictionary<Guid, PresenceLease>? Room, DateTimeOffset Now,
        RemoteLinkAccess Access);
    private sealed record PresenceLease(PresenceAuthority Authority, long Sequence, DateTimeOffset ExpiresAt, RemotePresenceParticipant Participant);
    private sealed record PresenceAuthority(ServicePrincipal Caller, LinkTicket? Ticket)
    {
        internal bool Matches(ServicePrincipal caller, LinkTicket? other) =>
            Caller == caller && Ticket?.Identity == other?.Identity && Ticket?.IsFolderGrant == other?.IsFolderGrant &&
            Ticket?.FolderFileId == other?.FolderFileId && Ticket?.Subject == other?.Subject &&
            Ticket?.CapacityId == other?.CapacityId && Ticket?.DeviceId == other?.DeviceId;
    }
}
