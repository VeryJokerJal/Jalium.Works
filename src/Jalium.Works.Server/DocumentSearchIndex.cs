using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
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
        bool incomplete = model is null;
        int size = 0;
        foreach (var row in Project(archive, model))
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(row.Text)) continue;
            if (entries.Count >= MaximumFields || size >= MaximumCharacters) { incomplete = true; break; }
            int count = Math.Min(row.Text.Length, Math.Min(MaximumCharacters - size, MaximumFieldCharacters));
            if (count < row.Text.Length)
            {
                incomplete = true;
                if (char.IsHighSurrogate(row.Text[count - 1])) count--;
            }
            if (count == 0) continue;
            entries.Add(count == row.Text.Length ? row : row with { Text = row.Text[..count] });
            size += count;
        }
        return new(entries.ToImmutable(), incomplete, token);
    }

    internal ImmutableArray<Match> Find(string text, RemoteSearchField? field, int limit, CancellationToken token)
    {
        var found = ImmutableArray.CreateBuilder<Match>();
        foreach (int index in FindCandidates(text))
        {
            token.ThrowIfCancellationRequested();
            var row = _entries[index];
            if (field is { } scope && row.Field != scope) continue;
            int start = row.Text.IndexOf(text, StringComparison.OrdinalIgnoreCase);
            if (start >= 0) found.Add(new(row, start, text.Length));
            if (found.Count >= limit) break;
        }
        return found.ToImmutable();
    }

    internal bool HasLocation(RemoteSearchLocation requested)
    {
        var target = requested with { Start = 0, Length = 0 };
        return _entries.Any(row => row.Location == target && requested.Start <= row.Text.Length &&
            requested.Length <= row.Text.Length - requested.Start);
    }

    internal static string Snippet(Match match)
    {
        string source = match.Entry.Text;
        int left = Math.Max(0, match.Start - 48), right = Math.Min(source.Length, match.Start + match.Length + 48);
        if (left > 0 && char.IsLowSurrogate(source[left])) left--;
        if (right < source.Length && char.IsLowSurrogate(source[right])) right++;
        var display = new StringBuilder(right - left + 2);
        if (left > 0) display.Append('…');
        foreach (char value in source.AsSpan(left, right - left))
            if (value is not (>= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
                display.Append(char.IsControl(value) ? ' ' : value);
        if (right < source.Length) display.Append('…');
        return display.ToString();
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

    private static IEnumerable<Entry> Project(DocumentArchive.ArchiveDocument archive, OfficeDocument? document)
    {
        yield return new(RemoteSearchField.Metadata, new(RemoteSearchLocationKind.DocumentName, archive.Current.ModelId), archive.Name);
        switch (document)
        {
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
