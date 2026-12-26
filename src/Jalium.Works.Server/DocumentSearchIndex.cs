using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed class DocumentSearchIndex
{
    private const int MaximumFields = 16_000;
    private const int MaximumCharacters = 1_000_000;
    private const int MaximumFieldCharacters = 32_768;
    private const int MaximumPostingKeys = 12_000;
    private readonly ImmutableArray<Entry> _entries;
    private readonly Dictionary<int, List<int>> _postings = [];
    private readonly List<int> _unicode = [];

    private DocumentSearchIndex(ImmutableArray<Entry> entries, bool incomplete, CancellationToken token)
    {
        _entries = entries;
        Incomplete = incomplete;
        for (int index = 0; index < entries.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            string text = entries[index].Text;
            if (text.Any(character => !char.IsAscii(character)))
            {
                _unicode.Add(index);
                continue;
            }
            var emitted = new HashSet<int>();
            for (int start = 0; start <= text.Length - 3; start++)
            {
                int key = Trigram(text.AsSpan(start, 3));
                if (!emitted.Add(key)) continue;
                if (!_postings.TryGetValue(key, out var rows))
                {
                    if (_postings.Count >= MaximumPostingKeys) continue;
                    _postings.Add(key, rows = []);
                }
                rows.Add(index);
            }
        }
    }

    internal bool Incomplete { get; }

    internal static DocumentSearchIndex Build(DocumentArchive.ArchiveDocument archive, OfficeDocument? model, CancellationToken token)
    {
        var entries = ImmutableArray.CreateBuilder<Entry>();
        var pdf = model is PdfDocument document ? PdfSdk.CreateTextIndex(document, archive.Current.Revision, token) : null;
        bool incomplete = model is null || pdf is { Incomplete: true };
        int size = 0;
        foreach (var row in Project(archive, model, pdf))
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(row.Text)) continue;
            if (entries.Count >= MaximumFields || size >= MaximumCharacters) { incomplete = true; break; }
            int count = Math.Min(row.Text.Length, Math.Min(MaximumCharacters - size, MaximumFieldCharacters));
            size += count;
            if (count < row.Text.Length)
            {
                incomplete = true;
                count = RemoteSearchText.PrefixLength(row.Text, count);
            }
            if (count == 0) continue;
            entries.Add(count == row.Text.Length ? row : row with { Text = row.Text[..count] });
        }
        return new(entries.ToImmutable(), incomplete, token);
    }

    internal static DocumentSearchIndex BuildAnnotations(DocumentArchive.ArchiveDocument archive, PdfDocument document,
        CancellationToken token)
    {
        var entries = ImmutableArray.CreateBuilder<Entry>();
        int size = 0;
        bool incomplete = false;
        foreach (var (page, total) in PdfAnnotationFile.SearchPages(document, token))
        {
            incomplete |= total > PdfTextIndex.MaximumPages;
            foreach (var (message, _, id, thread) in PdfReviewMessages.Project(archive.Id, page, token))
            {
                if (string.IsNullOrWhiteSpace(message.Contents)) continue;
                incomplete |= message.ContentsTruncated;
                if (entries.Count >= MaximumFields || message.Contents.Length > MaximumCharacters - size)
                    return new(entries.ToImmutable(), true, token);
                size += message.Contents.Length;
                entries.Add(new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.PdfAnnotation, id, thread)
                    { PageNumber = page.PageNumber }, message.Contents));
            }
        }
        return new(entries.ToImmutable(), incomplete, token);
    }

    internal ImmutableArray<Match> Find(string text, RemoteSearchField? field, int limit, bool includeWorksheetComments, CancellationToken token)
    {
        var found = ImmutableArray.CreateBuilder<Match>();
        foreach (int index in FindCandidates(text))
        {
            token.ThrowIfCancellationRequested();
            var row = _entries[index];
            if (field is { } scope && row.Field != scope) continue;
            if (!includeWorksheetComments && row.Location.Kind == RemoteSearchLocationKind.WorksheetComment) continue;
            int start = RemoteSearchText.Find(row.Text, text);
            if (start >= 0) found.Add(new(row, start, text.Length));
            if (found.Count >= limit) break;
        }
        return found.ToImmutable();
    }

    internal bool HasLocation(RemoteSearchLocation requested)
    {
        var target = requested with { Start = 0, Length = 0 };
        return _entries.Any(row => row.Location == target && RemoteSearchText.ContainsRange(row.Text, requested.Start, requested.Length));
    }

    internal static string Snippet(Match match) => RemoteSearchText.Snippet(match.Entry.Text, match.Start, match.Length);

    internal RemoteDocumentExcerpt? Excerpt(DocumentArchive.ArchiveDocument record, string term, RemoteSearchLocation requested)
    {
        var target = requested with { Start = 0, Length = 0 };
        var entry = _entries.FirstOrDefault(row => row.Location == target);
        if (entry is null || entry.Field == RemoteSearchField.Metadata || requested.Length != term.Length ||
            RemoteSearchText.Find(entry.Text, term) != requested.Start) return null;
        var (start, text, continues) = RemoteSearchText.Excerpt(entry.Text, requested.Start, requested.Length);
        return new(new(record.Id, record.Current.Revision, record.Name, record.Kind, entry.Field, requested, text),
            start, continues);
    }

    private IEnumerable<int> FindCandidates(string query)
    {
        if (query.Length < 3 || !char.IsAscii(query[0]) || !char.IsAscii(query[1]) || !char.IsAscii(query[2]) ||
            !_postings.TryGetValue(Trigram(query.AsSpan(0, 3)), out var rows)) return Enumerable.Range(0, _entries.Length);
        return rows.Concat(_unicode).Order();
    }

    private static int Trigram(ReadOnlySpan<char> characters)
    {
        static int Upper(char value) => value is >= 'a' and <= 'z' ? value - ('a' - 'A') : value;
        return Upper(characters[0]) << 14 | Upper(characters[1]) << 7 | Upper(characters[2]);
    }

    private static IEnumerable<Entry> Project(DocumentArchive.ArchiveDocument archive, OfficeDocument? document, PdfTextIndex? pdf)
    {
        yield return new(RemoteSearchField.Metadata, new(RemoteSearchLocationKind.DocumentName, archive.Current.ModelId), archive.Name);
        switch (document)
        {
            case PdfDocument when pdf is not null:
                foreach (var page in pdf.Pages)
                    yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.PdfPageText, pdf.DocumentId)
                        { PageNumber = page.PageNumber }, page.Text);
                break;
            case TextDocument text:
                foreach (var thread in text.CommentThreads)
                foreach (var message in thread.Messages)
                    yield return new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.TextComment, message.Id, thread.Id), message.Body);
                foreach (var paragraph in text.Paragraphs)
                    yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.Paragraph, paragraph.Id), paragraph.Text);
                foreach (var table in text.Tables)
                foreach (var row in table.Rows)
                foreach (var cell in row.Cells)
                foreach (var paragraph in cell.Paragraphs)
                    yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.TableParagraph, paragraph.Id, table.Id), paragraph.Text);
                foreach (var note in text.Notes)
                    yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.TextNote, note.Id, note.ParagraphId), note.Body);
                break;
            case WorkbookDocument workbook:
                foreach (var sheet in workbook.Sheets)
                    yield return new(RemoteSearchField.Metadata, new(RemoteSearchLocationKind.WorksheetName, sheet.Id), sheet.Name);
                foreach (var sheet in workbook.Sheets)
                foreach (var (address, note) in sheet.Notes.OrderBy(value => value.Key.Row).ThenBy(value => value.Key.Column))
                    yield return new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.WorksheetNote, note.Id, sheet.Id, address.Row, address.Column), note.Text);
                foreach (var sheet in workbook.Sheets)
                foreach (var (address, thread) in sheet.CommentThreads.OrderBy(value => value.Key.Row).ThenBy(value => value.Key.Column))
                foreach (var message in thread.Replies.Prepend(thread.Root))
                    yield return new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.WorksheetComment, message.Id, sheet.Id, address.Row, address.Column), message.Text);
                foreach (var sheet in workbook.Sheets)
                foreach (var (address, cell) in sheet.Cells.OrderBy(value => value.Key.Row).ThenBy(value => value.Key.Column))
                    yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.WorksheetCell, sheet.Id, Row: address.Row, Column: address.Column), cell.Input);
                break;
            case PresentationDocument deck:
                foreach (var thread in deck.CommentThreads)
                foreach (var message in thread.Messages)
                    yield return new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.SlideComment, message.Id, thread.Id), message.Body);
                foreach (var slide in deck.Slides)
                {
                    foreach (var item in slide.Objects)
                        yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.SlideObject, item.Id, slide.Id), item.Text);
                    yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.SlideNotes, slide.Id), slide.Notes);
                }
                break;
        }
    }

    internal sealed record Entry(RemoteSearchField Field, RemoteSearchLocation Location, string Text);
    internal sealed record Match(Entry Entry, int Start, int Length);
}
