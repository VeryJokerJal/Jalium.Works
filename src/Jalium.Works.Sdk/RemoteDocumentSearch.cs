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
    SlideObject, SlideNotes, SlideComment, WorksheetComment, PdfPageText, PdfAnnotation
}

/// <summary>A location in a particular document revision. Start and Length are UTF-16 offsets in the selected field.</summary>
public sealed record RemoteSearchLocation(RemoteSearchLocationKind Kind, Guid TargetId, Guid? ContainerId = null,
    int? Row = null, int? Column = null, int Start = 0, int Length = 0)
{
    /// <summary>One-based physical page number for selectable PDF text or a visible annotation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PageNumber { get; init; }
}

public sealed record RemoteDocumentSearchQuery(string Text, DocumentKind? Kind = null, RemoteSearchField? Field = null,
    Guid? DocumentId = null, int Limit = 25)
{
    /// <summary>Opt in to threaded worksheet results. Older v1 clients can only deserialize traditional worksheet notes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeWorksheetComments { get; init; }

    /// <summary>Include selectable page text from unprotected PDF files. No OCR is requested.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludePdfText { get; init; }

    /// <summary>Include visible PDF discussions with a complete reply chain. Independent of the page text option.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludePdfAnnotations { get; init; }
}

public sealed record RemoteDocumentSearchHit(Guid DocumentId, long Revision, string Name,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentKind>))] DocumentKind Kind,
    RemoteSearchField Field, RemoteSearchLocation Location, string Snippet);

/// <summary>A permission-projected page. Incomplete indicates a permitted revision was skipped or its index reached a budget.</summary>
public sealed record RemoteDocumentSearchResult(ImmutableArray<RemoteDocumentSearchHit> Hits, bool HasMore, bool Incomplete);

public sealed record RemoteSearchNavigationRequest(long Revision, RemoteSearchLocation Location);

/// <summary>A matching message read from a downloaded document. No server excerpt is used for navigation.</summary>
public sealed record RemoteSearchComment(Guid ThreadId, Guid MessageId, Guid? ReplyTo, string Author, bool Resolved, string MatchedText);

public sealed record RemoteSearchNavigation(Guid DocumentId, long Revision, Guid ModelId, RemoteSearchLocation Location)
{
    /// <summary>Resolve a message against the verified model of this revision. Server and local revision numbers are independent.</summary>
    public RemoteSearchComment? ResolveComment(OfficeDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (DocumentId == Guid.Empty || ModelId == Guid.Empty || ModelId != document.Id || Revision < 0 ||
            Location is not { TargetId: var id, ContainerId: Guid parent, PageNumber: null, Start: >= 0, Length: > 0 and <= 128 } loc ||
            id == Guid.Empty || parent == Guid.Empty) return null;
        switch (document)
        {
            case TextDocument text when loc is { Kind: RemoteSearchLocationKind.TextComment, Row: null, Column: null }:
            {
                var thread = text.CommentThreads.FirstOrDefault(item => item.Id == parent);
                return thread is not null && thread.Messages.FirstOrDefault(item => item.Id == id) is { } message
                    ? Match(parent, message.ReplyTo, message.Author, thread.Resolved, message.Body) : null;
            }
            case PresentationDocument deck when loc is { Kind: RemoteSearchLocationKind.SlideComment, Row: null, Column: null }:
            {
                var thread = deck.CommentThreads.FirstOrDefault(item => item.Id == parent);
                return thread is not null && thread.Messages.FirstOrDefault(item => item.Id == id) is { } message
                    ? Match(parent, message.ReplyTo, message.Author, thread.Resolved, message.Body) : null;
            }
            case WorkbookDocument book when loc.Kind == RemoteSearchLocationKind.WorksheetComment &&
                ToEditorLocation() is RemoteCellPresence cell:
            {
                var sheet = book.Sheets.FirstOrDefault(item => item.Id == cell.SheetId);
                if (sheet is null || !sheet.CommentThreads.TryGetValue(new(cell.CaretRow, cell.CaretColumn), out var thread)) return null;
                var message = thread.Id == id ? thread.Root : thread.Replies.FirstOrDefault(item => item.Id == id);
                return message is not null && book.CommentPeople.TryGetValue(message.PersonId, out var person)
                    ? Match(thread.Id, message.ParentId, person.DisplayName, thread.IsResolved, message.Text) : null;
            }
            default:
                return null;
        }

        RemoteSearchComment? Match(Guid thread, Guid? replyTo, string author, bool resolved, string body) =>
            RemoteSearchText.ContainsRange(body, loc.Start, loc.Length)
                ? new(thread, id, replyTo, author, resolved, body.Substring(loc.Start, loc.Length)) : null;
    }

    /// <summary>Translate a resolved location for a Works editor. Unsupported locations open at document level.</summary>
    public RemotePresenceLocation? ToEditorLocation()
    {
        if (Location is not { TargetId: var id, Start: >= 0, Length: > 0 } loc || id == Guid.Empty ||
            loc.Length > int.MaxValue - loc.Start || loc.PageNumber.HasValue &&
                loc.Kind is not (RemoteSearchLocationKind.PdfPageText or RemoteSearchLocationKind.PdfAnnotation))
            return null;
        switch (loc.Kind)
        {
            case RemoteSearchLocationKind.Paragraph:
            case RemoteSearchLocationKind.TableParagraph:
                return new RemoteTextPresence(id, loc.Start, id, loc.Start + loc.Length, id, loc.Start + loc.Length);
            case RemoteSearchLocationKind.WorksheetCell:
            case RemoteSearchLocationKind.WorksheetNote:
            case RemoteSearchLocationKind.WorksheetComment:
                var sheet = loc.Kind == RemoteSearchLocationKind.WorksheetCell ? id : loc.ContainerId;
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
            case RemoteSearchLocationKind.PdfPageText when id == ModelId && loc is
                { ContainerId: null, Row: null, Column: null, PageNumber: > 0, Length: <= 128 }:
            case RemoteSearchLocationKind.PdfAnnotation when loc.ContainerId is { } thread && thread != Guid.Empty &&
                loc is { Row: null, Column: null, PageNumber: > 0, Length: <= 128 }:
                return new RemotePagePresence(loc.PageNumber.Value);
            default:
                return null;
        }
    }
}
