using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

[JsonConverter(typeof(JsonStringEnumConverter<RemoteSearchField>))]
public enum RemoteSearchField { Metadata, Content, Comment }

[JsonConverter(typeof(JsonStringEnumConverter<RemoteSearchLocationKind>))]
public enum RemoteSearchLocationKind
{
    DocumentName, Paragraph, TableParagraph, TextNote, TextComment, WorksheetName, WorksheetCell, WorksheetNote,
    SlideObject, SlideNotes, SlideComment
}

/// <summary>A location in a particular document revision. Start and Length are UTF-16 offsets in the selected field.</summary>
public sealed record RemoteSearchLocation(RemoteSearchLocationKind Kind, Guid TargetId, Guid? ContainerId = null,
    int? Row = null, int? Column = null, int Start = 0, int Length = 0);

public sealed record RemoteDocumentSearchQuery(string Text, DocumentKind? Kind = null, RemoteSearchField? Field = null,
    Guid? DocumentId = null, int Limit = 25);

public sealed record RemoteDocumentSearchHit(Guid DocumentId, long Revision, string Name,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentKind>))] DocumentKind Kind,
    RemoteSearchField Field, RemoteSearchLocation Location, string Snippet);

/// <summary>A permission-projected page. Incomplete indicates a permitted revision was skipped or its index reached a budget.</summary>
public sealed record RemoteDocumentSearchResult(ImmutableArray<RemoteDocumentSearchHit> Hits, bool HasMore, bool Incomplete);

public sealed record RemoteSearchNavigationRequest(long Revision, RemoteSearchLocation Location);
public sealed record RemoteSearchNavigation(Guid DocumentId, long Revision, Guid ModelId, RemoteSearchLocation Location);
