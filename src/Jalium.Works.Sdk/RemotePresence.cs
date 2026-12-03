using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public enum RemotePresenceMode { Watching, Active }

/// <summary>A logical location in the acknowledged service revision, independent of zoom and device pixels.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RemoteTextPresence), "text")]
[JsonDerivedType(typeof(RemoteCellPresence), "cells")]
[JsonDerivedType(typeof(RemoteSlidePresence), "slide")]
[JsonDerivedType(typeof(RemotePagePresence), "page")]
public abstract record RemotePresenceLocation;

public sealed record RemoteTextPresence(Guid StartParagraph, int StartOffset, Guid EndParagraph, int EndOffset,
    Guid CaretParagraph, int CaretOffset) : RemotePresenceLocation;

public sealed record RemoteCellPresence(Guid SheetId, int Top, int Left, int Bottom, int Right,
    int CaretRow, int CaretColumn) : RemotePresenceLocation
{
    internal bool HasValidBounds() =>
        Top >= 0 && Top <= Bottom && Bottom < CellAddress.RowCount &&
        Left >= 0 && Left <= Right && Right < CellAddress.ColumnCount &&
        (uint)CaretRow < CellAddress.RowCount && (uint)CaretColumn < CellAddress.ColumnCount;
}

public sealed record RemoteSlidePresence(Guid SlideId, ImmutableArray<Guid> ObjectIds) : RemotePresenceLocation;

public sealed record RemotePagePresence(int PageNumber) : RemotePresenceLocation;

/// <summary>Use a fresh random connection ID at sequence zero, then increment the sequence on each pulse.</summary>
public sealed record RemotePresencePulse(Guid ConnectionId, long Sequence, RemotePresenceMode Mode,
    long? Revision = null, RemotePresenceLocation? Location = null);

public sealed record RemotePresenceParticipant(Guid Id, string Label, int Color, RemotePresenceMode Mode,
    RemoteLinkAccess Access, long? Revision = null, RemotePresenceLocation? Location = null);

public sealed record RemotePresenceSnapshot(long Revision, Guid? SelfId, int LeaseSeconds,
    ImmutableArray<RemotePresenceParticipant> Participants);

public sealed partial class WorksSharedDocumentSession
{
    public Task<RemotePresenceSnapshot> ReadPresenceAsync(CancellationToken token = default) =>
        Read(Request(HttpMethod.Get, "/presence"), WorksProtocolJson.Default.RemotePresenceSnapshot, token);

    public Task<RemotePresenceSnapshot> PulsePresenceAsync(RemotePresencePulse pulse, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pulse);
        var request = Request(HttpMethod.Post, "/presence");
        request.Content = JsonContent.Create(pulse, WorksProtocolJson.Default.RemotePresencePulse);
        return Read(request, WorksProtocolJson.Default.RemotePresenceSnapshot, token);
    }

    public Task LeavePresenceAsync(Guid connectionId, CancellationToken token = default) =>
        _transport.DeleteAsync(Request(HttpMethod.Delete, $"/presence/{connectionId:D}"), token);
}

public sealed partial class WorksDocumentClient
{
    public Task<RemotePresenceSnapshot> ReadPresenceAsync(Guid documentId, CancellationToken token = default) =>
        Read(DocumentPath(documentId) + "/presence", WorksProtocolJson.Default.RemotePresenceSnapshot, token);

    public Task<RemotePresenceSnapshot> PulsePresenceAsync(Guid documentId, RemotePresencePulse pulse, CancellationToken token = default) =>
        Post(DocumentPath(documentId) + "/presence", pulse, WorksProtocolJson.Default.RemotePresencePulse,
            WorksProtocolJson.Default.RemotePresenceSnapshot, token);

    public Task LeavePresenceAsync(Guid documentId, Guid connectionId, CancellationToken token = default) =>
        _transport.DeleteAsync($"{DocumentPath(documentId)}/presence/{connectionId:D}", token);
}
