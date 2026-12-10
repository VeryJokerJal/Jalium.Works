using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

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

    /// <summary>The number of open tasks on this thread that are visible to the reviewer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int OpenTasks { get; init; }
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

    /// <summary>Number of Word threads whose original text range can no longer be located, when available to the editor.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int DetachedThreadCount { get; init; }

    /// <summary>In this view, the target identifies the detached thread and carries its original quote.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDetached { get; init; }

    /// <summary>Whether the current grant allows workflow changes to these threads.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanManageThreads { get; init; }

    /// <summary>Whether the current reviewer can select recipients from the document's granted accounts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanMention { get; init; }

    /// <summary>Whether the current registered reviewer may assign tasks on visible threads.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanAssignTasks { get; init; }
}

/// <summary>Appends a comment or reply to a target obtained from the current review revision.</summary>
public sealed record RemoteReviewPost(long BaseRevision, Guid IdempotencyKey, Guid TargetId, string Body,
    string? Cell = null, Guid? ThreadId = null, string? Quote = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemotePdfReviewPlacement? PdfPlacement { get; init; }

    public const int MaximumMentionedSubjects = 8;

    /// <summary>Explicit inbox recipients selected from the available document review recipients.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<Guid> MentionedSubjects { get; init; }
}

public sealed record RemoteReviewRecipient(Guid SubjectId, string Name);
public sealed record RemoteReviewRecipients(ImmutableArray<RemoteReviewRecipient> Recipients)
{
    /// <summary>The registered reviewer, available for self-assignment.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteReviewRecipient? Self { get; init; }
}

/// <summary>Sets the status of a Word, Excel or PowerPoint thread at its current visible target.</summary>
public sealed record RemoteReviewResolution(long BaseRevision, Guid IdempotencyKey, Guid TargetId, Guid ThreadId,
    [property: JsonRequired] bool Resolved, string? Cell = null);

/// <summary>Moves a detached Word thread to an explicitly selected paragraph or unique quote within it.</summary>
public sealed record RemoteReviewAnchorRepair(long BaseRevision, Guid IdempotencyKey, Guid TargetId, Guid ThreadId, string? Quote = null);

public sealed partial class WorksSharedDocumentSession
{
    /// <summary>Reads visible review anchors and a bounded page of messages without retrieving an editing snapshot.</summary>
    public Task<RemoteReviewPage> ReadReviewAsync(int position = 1, string? cell = null, int offset = 0, CancellationToken token = default) =>
        ReadReviewPageAsync(position, cell, offset, detached: false, token);

    /// <summary>For a Word editing grant, reads one thread at its original, detached anchor.</summary>
    public Task<RemoteReviewPage> ReadDetachedReviewAsync(int position = 1, int offset = 0, CancellationToken token = default) =>
        ReadReviewPageAsync(position, null, offset, detached: true, token);

    /// <summary>Lists accounts with direct document access when the reviewer is also a registered document reader.</summary>
    public Task<RemoteReviewRecipients> ListReviewRecipientsAsync(CancellationToken token = default) =>
        Read(Request(HttpMethod.Get, "/review/recipients"), WorksProtocolJson.Default.RemoteReviewRecipients, token);

    public Task<RemoteDocumentVersion> PostReviewAsync(RemoteReviewPost post, CancellationToken token = default) =>
        WriteReviewAsync("/review", post, WorksProtocolJson.Default.RemoteReviewPost, token);

    public Task<RemoteDocumentVersion> SetReviewThreadResolvedAsync(RemoteReviewResolution update, CancellationToken token = default) =>
        WriteReviewAsync("/review/resolution", update, WorksProtocolJson.Default.RemoteReviewResolution, token);

    public Task<RemoteDocumentVersion> RepairReviewAnchorAsync(RemoteReviewAnchorRepair repair, CancellationToken token = default) =>
        WriteReviewAsync("/review/anchor", repair, WorksProtocolJson.Default.RemoteReviewAnchorRepair, token);

    private Task<RemoteReviewPage> ReadReviewPageAsync(int position, string? cell, int offset, bool detached, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(position);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        string path = FormattableString.Invariant($"/review?position={position}&offset={offset}");
        if (detached) path += "&detached=true";
        if (!string.IsNullOrWhiteSpace(cell)) path += "&cell=" + Uri.EscapeDataString(cell);
        return Read(Request(HttpMethod.Get, path), WorksProtocolJson.Default.RemoteReviewPage, token);
    }

    private Task<RemoteDocumentVersion> WriteReviewAsync<T>(string path, T update, JsonTypeInfo<T> json, CancellationToken token) where T : class
    {
        ArgumentNullException.ThrowIfNull(update);
        var request = Request(HttpMethod.Post, path);
        request.Content = JsonContent.Create(update, json);
        return Read(request, WorksProtocolJson.Default.RemoteDocumentVersion, token);
    }
}
