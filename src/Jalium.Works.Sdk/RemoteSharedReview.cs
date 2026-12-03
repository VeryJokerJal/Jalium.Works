using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

public sealed record RemoteReviewTarget(Guid Id, string Label, string? Excerpt = null, string? Cell = null, bool CanPost = true)
{
    public int? PdfPageNumber { get; init; }
}

public sealed record RemoteReviewMessage(Guid ThreadId, Guid Id, string Author, string Body,
    DateTimeOffset? CreatedAt, bool IsReply, bool IsResolved)
{
    public RemotePdfReviewMarkup? PdfMarkup { get; init; }
    public bool CanReply { get; init; } = true;
}

public enum RemotePdfReviewKind { Note, Highlight, Underline, Ink, Stamp }

/// <summary>Coordinates are normalized to the rotated visible crop box, with the origin at its upper left.</summary>
public readonly record struct RemotePdfReviewPoint(double X, double Y);
public readonly record struct RemotePdfReviewBox(double Left, double Top, double Right, double Bottom);

public sealed record RemotePdfReviewMarkup(RemotePdfReviewKind Kind, RemotePdfReviewBox Bounds);

/// <summary>On a PDF page, omit bounds for a page note or when replying to an existing thread.</summary>
public sealed record RemotePdfReviewPlacement(int PageNumber, RemotePdfReviewKind Kind = RemotePdfReviewKind.Note,
    RemotePdfReviewBox? Bounds = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<RemotePdfReviewPoint> Stroke { get; init; } = [];
}

/// <summary>A page of discussion on a paragraph, worksheet cell, visible slide, or PDF page.</summary>
public sealed record RemoteReviewPage(long Revision, int Position, int TargetCount, RemoteReviewTarget? Target,
    int Offset, int MessageCount, ImmutableArray<RemoteReviewMessage> Messages)
{
    public int? PreviousOffset => Offset > 0 ? Math.Max(0, Offset - SharedReviewComments.PageSize) : null;
    public int? NextOffset => Offset + Messages.Length < MessageCount ? Offset + Messages.Length : null;
}

/// <summary>Appends a comment or reply to a target obtained from the current review revision.</summary>
public sealed record RemoteReviewPost(long BaseRevision, Guid IdempotencyKey, Guid TargetId, string Body,
    string? Cell = null, Guid? ThreadId = null, string? Quote = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemotePdfReviewPlacement? PdfPlacement { get; init; }
}

public sealed partial class WorksSharedDocumentSession
{
    /// <summary>Reads visible review anchors and a bounded page of messages without retrieving an editing snapshot.</summary>
    public Task<RemoteReviewPage> ReadReviewAsync(int position = 1, string? cell = null, int offset = 0, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(position);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        string path = FormattableString.Invariant($"/review?position={position}&offset={offset}");
        if (!string.IsNullOrWhiteSpace(cell)) path += "&cell=" + Uri.EscapeDataString(cell);
        return Read(Request(HttpMethod.Get, path), WorksProtocolJson.Default.RemoteReviewPage, token);
    }

    public Task<RemoteDocumentVersion> PostReviewAsync(RemoteReviewPost post, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(post);
        var request = Request(HttpMethod.Post, "/review");
        request.Content = JsonContent.Create(post, WorksProtocolJson.Default.RemoteReviewPost);
        return Read(request, WorksProtocolJson.Default.RemoteDocumentVersion, token);
    }
}
