using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed record RemoteRevisionReference(Guid DocumentId, long Revision);

public sealed record RemoteDocumentHistory(string Name,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentKind>))] DocumentKind Kind,
    long HeadRevision, RemoteDocumentRole Role, ImmutableArray<RemoteDocumentVersion> Versions, long? NextBeforeRevision,
    RemoteRevisionReference? ConflictSource = null);

public sealed record RemoteVersionLabelRequest(string? Label, string? ExpectedLabel);
public sealed record RemoteDocumentComparisonRequest(RemoteRevisionReference Before, RemoteRevisionReference After);
public sealed record RemoteComparedVersion(Guid DocumentId, string DocumentName, RemoteDocumentVersion Version);

public sealed record RemoteDocumentComparison(RemoteComparedVersion Before, RemoteComparedVersion After,
    bool SameArtifact, DocumentComparison Comparison);

public sealed partial class WorksDocumentClient
{
    /// <summary>Read a newest-first page. Pass the returned cursor to read strictly earlier revisions.</summary>
    public Task<RemoteDocumentHistory> ListRecentVersionsAsync(Guid id, long? before = null, int limit = 25, CancellationToken token = default)
        => Read(FormattableString.Invariant($"{DocumentPath(id)}/versions/recent?limit={limit}") +
            (before is { } cutoff ? FormattableString.Invariant($"&before={cutoff}") : ""),
            WorksProtocolJson.Default.RemoteDocumentHistory, token);

    /// <summary>Set or clear a name if the version still has the expected name.</summary>
    public Task<RemoteDocumentVersion> SetVersionLabelAsync(Guid id, long revision, RemoteVersionLabelRequest request,
        CancellationToken token = default)
        => Post(FormattableString.Invariant($"{DocumentPath(id)}/versions/{revision}/label"), request,
            WorksProtocolJson.Default.RemoteVersionLabelRequest, WorksProtocolJson.Default.RemoteDocumentVersion, token);

    /// <summary>Compare exact revisions of the same document kind. Both revisions require current read access.</summary>
    public Task<RemoteDocumentComparison> CompareVersionsAsync(RemoteDocumentComparisonRequest request, CancellationToken token = default)
        => Post(Root + "/versions/compare", request, WorksProtocolJson.Default.RemoteDocumentComparisonRequest,
            WorksProtocolJson.Default.RemoteDocumentComparison, token);
}
