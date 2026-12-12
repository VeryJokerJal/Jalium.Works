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
public sealed record RemoteSearchNavigation(Guid DocumentId, long Revision, Guid ModelId, RemoteSearchLocation Location)
{
    /// <summary>Translate a resolved location for a Works editor. Unsupported locations open at document level.</summary>
    public RemotePresenceLocation? ToEditorLocation()
    {
        if (Location is not { TargetId: var id, Start: >= 0, Length: > 0 } loc || id == Guid.Empty ||
            loc.Length > int.MaxValue - loc.Start) return null;
        switch (loc.Kind)
        {
            case RemoteSearchLocationKind.Paragraph:
            case RemoteSearchLocationKind.TableParagraph:
                return new RemoteTextPresence(id, loc.Start, id, loc.Start + loc.Length, id, loc.Start + loc.Length);
            case RemoteSearchLocationKind.WorksheetCell:
            case RemoteSearchLocationKind.WorksheetNote:
                var sheet = loc.Kind == RemoteSearchLocationKind.WorksheetNote ? loc.ContainerId : id;
                if (sheet is not { } target || target == Guid.Empty || loc.Row is not int row || loc.Column is not int col)
                    return null;
                var cell = new RemoteCellPresence(target, row, col, row, col, row, col);
                return cell.HasValidBounds() ? cell : null;
            case RemoteSearchLocationKind.WorksheetName:
                return new RemoteCellPresence(id, 0, 0, 0, 0, 0, 0);
            case RemoteSearchLocationKind.SlideNotes:
                return new RemoteSlidePresence(id, []);
            case RemoteSearchLocationKind.SlideObject when loc.ContainerId is { } slide && slide != Guid.Empty:
                return new RemoteSlidePresence(slide, [id]);
            default:
                return null;
        }
    }
}
