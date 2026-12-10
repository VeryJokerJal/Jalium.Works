using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>A rectangle of table cells bounded by stable row IDs and inclusive zero-based grid columns.</summary>
public sealed record TextBookmarkTableColumns(Guid TableId, Guid FirstRowId, Guid LastRowId, int FirstColumn, int LastColumn);

/// <summary>A named range in the main Word story, with UTF-16 offsets inside its endpoint paragraphs.</summary>
public sealed record TextBookmarkRange(Guid Id, string Name, TextRangePoint Start, TextRangePoint End)
{
    /// <summary>The exact table rectangle when the selected cells form a discontiguous text range.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextBookmarkTableColumns? TableColumns { get; init; }
}

/// <summary>Creates, updates, or removes one bookmark without replacing other navigation metadata.</summary>
public sealed record SetTextBookmark(Guid BookmarkId, TextBookmarkRange? Bookmark) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Bookmark switch
    {
        { TableColumns: { } columns } => [BookmarkId, columns.TableId, .. new[] { columns.FirstRowId, columns.LastRowId }.Distinct()],
        { } mark => [BookmarkId, .. new[] { mark.Start.ParagraphId, mark.End.ParagraphId }.Distinct()],
        _ => [BookmarkId]
    };

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持正文书签。");
        var normalized = Bookmark is { } range ? TextNavigation.NormalizeTableBookmark(text, range) : null;
        if (BookmarkId == Guid.Empty || Bookmark is not null &&
            (normalized is null || normalized.Id != BookmarkId || !TextNavigation.IsBookmarkName(normalized.Name) ||
                !TextNavigation.CanLocate(text, normalized)))
            throw new InvalidDataException("书签名称或范围无效。");
        var current = TextNavigation.Bookmarks(text).FirstOrDefault(bookmark => bookmark.Id == BookmarkId);
        if (current == normalized) return text;
        var updated = TextNavigation.UpdateBookmarks(text, new Dictionary<Guid, TextBookmarkRange?> { [BookmarkId] = normalized });
        DocumentValidation.TextBody(updated.Paragraphs, updated.Tables, updated.Assets, updated.PagePictures);
        return updated;
    }
}

public static partial class TextNavigation
{
    public static IEnumerable<TextBookmarkRange> Bookmarks(TextDocument document)
    {
        foreach (var paragraph in Story(document))
            foreach (var bookmark in paragraph.Bookmarks)
                yield return Range(paragraph, bookmark);
    }

    public static TextBookmarkRange? FindBookmark(TextDocument document, string name) =>
        Bookmarks(document).FirstOrDefault(bookmark => string.Equals(bookmark.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads the current text of a bookmark. Paragraph boundaries are returned as line feeds.</summary>
    public static string BookmarkText(TextDocument document, TextBookmarkRange bookmark, int maximumLength = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumLength);
        var text = new System.Text.StringBuilder();
        bool scoped = bookmark.TableColumns is not null;
        bool inside = false;
        var paragraphs = scoped ? TableBookmarkParagraphs(document, bookmark) : Story(document);
        foreach (var paragraph in paragraphs)
        {
            bool first = !scoped && paragraph.Id == bookmark.Start.ParagraphId;
            if (!scoped && !inside && !first) continue;
            if (inside && text.Length < maximumLength) text.Append('\n');
            inside = true;
            bool last = !scoped && paragraph.Id == bookmark.End.ParagraphId;
            string content = paragraph.Text;
            int start = first ? bookmark.Start.Offset : 0;
            int length = (last ? bookmark.End.Offset : content.Length) - start;
            if (!ValidSpan(content, start, length)) return "";
            int take = Math.Min(length, maximumLength - text.Length);
            if (!Boundary(content, start + take)) take--;
            text.Append(content.AsSpan(start, take));
            if (last || take != length || text.Length >= maximumLength) break;
        }
        return text.ToString();
    }

    internal static TextBookmarkRange Range(TextParagraph paragraph, ParagraphBookmark bookmark) =>
        new(bookmark.Id, bookmark.Name, new(paragraph.Id, bookmark.Start),
            bookmark.End ?? new(paragraph.Id, bookmark.Start + bookmark.Length)) { TableColumns = bookmark.TableColumns };

    internal static IEnumerable<TextParagraph> Story(TextDocument document) =>
        new TextTableHierarchy(document.Tables).BodyParagraphs(document.Paragraphs);

    internal static bool CanLocate(TextDocument document, TextBookmarkRange bookmark) =>
        new BookmarkStory(document).Contains(bookmark);

    internal static TextDocument AttachImportedBookmarks(TextDocument document, IEnumerable<TextBookmarkRange> bookmarks, Action reportLoss)
    {
        var story = new BookmarkStory(document);
        var counts = new Dictionary<Guid, int>();
        var updates = new Dictionary<Guid, TextBookmarkRange?>();
        foreach (var imported in bookmarks)
        {
            if (NormalizeTableBookmark(document, imported) is not { } bookmark)
            {
                reportLoss();
                continue;
            }
            int count = counts.GetValueOrDefault(bookmark.Start.ParagraphId);
            if (count >= MaximumPerParagraph || !story.Contains(bookmark) || !updates.TryAdd(bookmark.Id, bookmark))
            {
                reportLoss();
                continue;
            }
            counts[bookmark.Start.ParagraphId] = count + 1;
        }
        return UpdateBookmarks(document, updates);
    }

    internal static void ValidateBookmarkEnds(TextDocument document)
    {
        if (!TextComments.Paragraphs(document).Any(paragraph =>
            paragraph.Bookmarks.Any(mark => mark.End is not null || mark.TableColumns is not null))) return;
        var story = new BookmarkStory(document);
        foreach (var paragraph in story.Paragraphs)
            foreach (var bookmark in paragraph.Bookmarks)
            {
                var range = Range(paragraph, bookmark);
                if (bookmark.TableColumns is not null && NormalizeTableBookmark(document, range) != range)
                    throw new InvalidDataException("表格列书签必须覆盖同一表格内的有效单元格。");
                if (bookmark.End is { } end && (end.ParagraphId == paragraph.Id || !story.Contains(range)))
                    throw new InvalidDataException("跨段书签的终点必须位于正文中，且不能早于书签起点。");
            }
    }

    internal static TextDocument UpdateBookmarks(TextDocument document, IReadOnlyDictionary<Guid, TextBookmarkRange?> updates)
    {
        if (updates.Count == 0) return document;
        var incoming = updates.Values.OfType<TextBookmarkRange>().ToLookup(mark => mark.Start.ParagraphId);
        return RewriteParagraphs(document, paragraph =>
        {
            if (!paragraph.Bookmarks.Any(mark => updates.ContainsKey(mark.Id)) && !incoming.Contains(paragraph.Id)) return paragraph;
            var bookmarks = paragraph.Bookmarks.Where(mark => !updates.ContainsKey(mark.Id)).Concat(incoming[paragraph.Id].Select(mark =>
                mark.Start.ParagraphId == mark.End.ParagraphId
                    ? new ParagraphBookmark(mark.Id, mark.Name, mark.Start.Offset, mark.End.Offset - mark.Start.Offset)
                        { TableColumns = mark.TableColumns }
                    : new ParagraphBookmark(mark.Id, mark.Name, mark.Start.Offset) { End = mark.End, TableColumns = mark.TableColumns }))
                .OrderBy(mark => mark.Start).ToImmutableArray();
            return paragraph.Bookmarks.SequenceEqual(bookmarks) ? paragraph : paragraph with { Bookmarks = bookmarks };
        });
    }

    internal static TextDocument RemapBookmarks(TextDocument before, TextDocument after,
        IReadOnlyDictionary<Guid, List<TextCacheChange>>? exact = null, bool spanningOnly = false)
    {
        if (before.Paragraphs == after.Paragraphs && before.Tables == after.Tables ||
            !TextComments.Paragraphs(before).Any(paragraph => !paragraph.Bookmarks.IsEmpty)) return after;
        var old = new BookmarkStory(before);
        var next = new BookmarkStory(after);
        bool sameSequence = old.Paragraphs.Select(paragraph => paragraph.Id).SequenceEqual(next.Paragraphs.Select(paragraph => paragraph.Id));
        var structural = sameSequence ? [] : StructuralChanges(old, next);
        var updates = new Dictionary<Guid, TextBookmarkRange?>();
        var localChanges = new Dictionary<Guid, TextCacheChange>();
        foreach (var paragraph in old.Paragraphs)
        foreach (var bookmark in paragraph.Bookmarks)
        {
            if (bookmark.TableColumns is not null) continue;
            if (bookmark.End is null && (spanningOnly || sameSequence ||
                !structural.ContainsKey(paragraph.Id) && next.Index.ContainsKey(paragraph.Id))) continue;
            if (bookmark.End is null && !next.Index.ContainsKey(paragraph.Id) &&
                (TextHeadingReferences.IsHeadingBookmark(bookmark.Name) ||
                    !structural.TryGetValue(paragraph.Id, out var gap) || gap.Paragraphs.Length == 0))
                continue;
            var range = Range(paragraph, bookmark);
            var start = Map(range.Start, end: false);
            var end = range.End == range.Start ? start : Map(range.End, end: true);
            if (start is null) start = end;
            if (end is null) end = start;
            if (start is not null && end is not null && next.After(start, end))
                end = start;
            var mapped = start is not null && end is not null ? range with { Start = start, End = end } : null;
            // A structural edit can have already shifted the copy held by the first paragraph.
            // Rebuild that copy from the original range in the same transaction as the text.
            if (!sameSequence || mapped != range ||
                next.Find(range.Start.ParagraphId)?.Bookmarks.FirstOrDefault(mark => mark.Id == bookmark.Id) != bookmark)
                updates.Add(bookmark.Id, mapped);
        }
        return UpdateBookmarks(after, updates);

        TextRangePoint? Map(TextRangePoint point, bool end)
        {
            if (structural.TryGetValue(point.ParagraphId, out var mapping))
                return mapping.Map(point.Offset, end);
            if (next.Find(point.ParagraphId) is not { } target) return null;
            if (exact is not null)
            {
                int offset = point.Offset;
                if (exact.TryGetValue(point.ParagraphId, out var changes))
                    foreach (var change in changes) offset = MapOffset(offset, change, end);
                return point with { Offset = offset };
            }
            if (!localChanges.TryGetValue(point.ParagraphId, out var changeAt))
            {
                var prior = old.Find(point.ParagraphId)!;
                var (start, oldEnd, newEnd) = ChangedRange(prior.Text, target.Text);
                localChanges.Add(point.ParagraphId, changeAt = new(start, oldEnd - start, newEnd - start));
            }
            return point with { Offset = MapOffset(point.Offset, changeAt, end) };
        }
    }

    internal static TextDocument RemapBookmarkEdit(TextDocument before, TextDocument after, Guid paragraphId,
        int start, int oldLength, int newLength) =>
        RemapBookmarks(before, after, new Dictionary<Guid, List<TextCacheChange>>
        {
            [paragraphId] = [new(start, oldLength, newLength)]
        });

    private static int MapOffset(int offset, TextCacheChange change, bool end, bool split = false)
    {
        // Word includes text inserted at the first boundary and excludes text at the last one.
        // A paragraph split instead leaves the first boundary with the text that moves.
        if (offset < change.Start || offset == change.Start && (!split || change.OldLength != 0 || end)) return offset;
        if (offset >= change.End) return offset + change.NewLength - change.OldLength;
        return end ? change.Start : change.Start + change.NewLength;
    }

    private static Dictionary<Guid, BookmarkGap> StructuralChanges(BookmarkStory before, BookmarkStory after)
    {
        var result = new Dictionary<Guid, BookmarkGap>();
        var unchanged = before.Paragraphs.Where(paragraph => after.Find(paragraph.Id) is { } next &&
            (paragraph == next || paragraph.Runs == next.Runs || paragraph.Text == next.Text)).ToArray();
        // IDs continue to locate moved paragraphs. A reordered story has no unambiguous split/merge boundary.
        if (!before.Paragraphs.Where(paragraph => after.Index.ContainsKey(paragraph.Id)).Select(paragraph => paragraph.Id)
            .SequenceEqual(after.Paragraphs.Where(paragraph => before.Index.ContainsKey(paragraph.Id)).Select(paragraph => paragraph.Id)))
            return result;
        int startBefore = 0, startAfter = 0;
        foreach (var anchor in unchanged)
        {
            int endBefore = before.Index[anchor.Id], endAfter = after.Index[anchor.Id];
            AddGap(endBefore, endAfter);
            startBefore = endBefore + 1;
            startAfter = endAfter + 1;
        }
        AddGap(before.Paragraphs.Length, after.Paragraphs.Length);
        return result;

        void AddGap(int endBefore, int endAfter)
        {
            if (startBefore == endBefore) return;
            var old = before.Paragraphs[startBefore..endBefore];
            var next = after.Paragraphs[startAfter..endAfter];
            if (old.Select(paragraph => paragraph.Id).SequenceEqual(next.Select(paragraph => paragraph.Id))) return;
            var oldTexts = old.Select(paragraph => paragraph.Text).ToArray();
            var texts = next.Select(paragraph => paragraph.Text).ToArray();
            var (start, oldEnd, newEnd) = ChangedRange(string.Join('\0', oldTexts), string.Join('\0', texts));
            var change = new TextCacheChange(start, oldEnd - start, newEnd - start);
            TextRangePoint fallback = startAfter > 0
                ? new(after.Paragraphs[startAfter - 1].Id, after.Paragraphs[startAfter - 1].Text.Length)
                : new(after.Paragraphs[0].Id, 0);
            var index = new int[texts.Length];
            for (int item = 1; item < index.Length; item++) index[item] = index[item - 1] + texts[item - 1].Length + 1;
            for (int item = 0, position = 0; item < old.Length; item++)
            {
                result.Add(old[item].Id, new(position, change, next, index, fallback));
                position += oldTexts[item].Length + 1;
            }
        }
    }

    private sealed record BookmarkGap(int Start, TextCacheChange Change, TextParagraph[] Paragraphs, int[] Index, TextRangePoint Fallback)
    {
        internal TextRangePoint Map(int offset, bool end)
        {
            if (Index.Length == 0) return Fallback;
            int position = MapOffset(Start + offset, Change, end, split: true);
            int item = Array.BinarySearch(Index, position);
            if (item < 0) item = ~item - 1;
            return new(Paragraphs[item].Id, position - Index[item]);
        }
    }

    private sealed class BookmarkStory
    {
        internal BookmarkStory(TextDocument document)
        {
            Paragraphs = Story(document).ToArray();
            Index = new Dictionary<Guid, int>(Paragraphs.Length);
            for (int index = 0; index < Paragraphs.Length; index++) Index.Add(Paragraphs[index].Id, index);
        }
        internal TextParagraph[] Paragraphs { get; }
        internal Dictionary<Guid, int> Index { get; }
        internal TextParagraph? Find(Guid id) => Index.TryGetValue(id, out int index) ? Paragraphs[index] : null;
        internal bool After(TextRangePoint start, TextRangePoint end) => start.ParagraphId == end.ParagraphId
            ? start.Offset > end.Offset : Index[start.ParagraphId] > Index[end.ParagraphId];
        internal bool Contains(TextBookmarkRange bookmark) => bookmark.Start is { } start && bookmark.End is { } end &&
            Find(start.ParagraphId) is { } first && Find(end.ParagraphId) is { } last &&
            ValidSpan(first.Text, start.Offset, 0) && ValidSpan(last.Text, end.Offset, 0) && !After(start, end);
    }

    internal static TextDocument RewriteParagraphs(TextDocument document, Func<TextParagraph, TextParagraph> rewrite)
    {
        var paragraphs = Map(document.Paragraphs, rewrite);
        var tables = Map(document.Tables, table =>
        {
            var rows = Map(table.Rows, row =>
            {
                var cells = Map(row.Cells, cell =>
                {
                    var content = Map(cell.Paragraphs, rewrite);
                    return content == cell.Paragraphs ? cell : cell with { Paragraphs = content };
                });
                return cells == row.Cells ? row : row with { Cells = cells };
            });
            return rows == table.Rows ? table : table with { Rows = rows };
        });
        return paragraphs == document.Paragraphs && tables == document.Tables ? document : document with { Paragraphs = paragraphs, Tables = tables };
    }

    private static ImmutableArray<T> Map<T>(ImmutableArray<T> previous, Func<T, T> rewrite) where T : class
    {
        ImmutableArray<T>.Builder? result = null;
        for (int index = 0; index < previous.Length; index++)
        {
            var value = rewrite(previous[index]);
            if (!ReferenceEquals(previous[index], value)) (result ??= previous.ToBuilder())[index] = value;
        }
        return result?.MoveToImmutable() ?? previous;
    }
}
