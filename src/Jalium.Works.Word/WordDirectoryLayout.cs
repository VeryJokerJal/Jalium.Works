using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    private sealed class DirectoryLayout
    {
        private readonly TextDocument _document;
        private readonly Dictionary<string, TextBookmarkRange> _bookmarks;
        private readonly Dictionary<Guid, int> _paragraphOrder;
        private readonly DirectoryEntry[] _entries;
        private readonly Dictionary<string, int> _categories;
        private readonly CancellationToken _token;
        private string[] _links = [];

        internal DirectoryLayout(TextDocument document, TextParagraph[] paragraphs, CancellationToken token)
        {
            _document = document;
            _token = token;
            _bookmarks = TextNavigation.Bookmarks(document).ToDictionary(bookmark => bookmark.Name, StringComparer.OrdinalIgnoreCase);
            _paragraphOrder = paragraphs.Select((paragraph, index) => (paragraph.Id, index)).ToDictionary(item => item.Id, item => item.index);
            _entries = [.. DirectoryMarks(document).Select(Resolve)];
            _categories = DefinedCitationCategories(_entries.Select(entry => entry.Mark.Citation).OfType<WordAuthorityCitation>());

            DirectoryEntry Resolve(WordDirectoryMark mark)
            {
                token.ThrowIfCancellationRequested();
                string? rangeName = mark.IndexEntry?.PageRangeBookmark ?? mark.Citation?.PageRangeBookmark;
                if (rangeName is null) return new(mark, mark.Position, mark.Position);
                if (!_bookmarks.TryGetValue(rangeName, out var range) || !_paragraphOrder.ContainsKey(range.Start.ParagraphId) ||
                    !_paragraphOrder.TryGetValue(range.End.ParagraphId, out int end))
                    return new(mark, mark.Position, mark.Position, MissingBookmark: rangeName);

                var last = range.End;
                if (last != range.Start)
                {
                    if (last.Offset > 0) last = last with { Offset = last.Offset - 1 };
                    else if (end > 0 && range.TableColumns is null)
                    {
                        var previous = paragraphs[end - 1];
                        last = new TextRangePoint(previous.Id, previous.Text.Length);
                    }
                }
                return new(mark, range.Start, last, range.Id);
            }
        }

        internal TextDocument Locate(TextDocument document, HashSet<WordLayoutAnchor> anchors)
        {
            if (_entries.Length == 0) return document;
            var targets = new ReferenceAnchor[_entries.Length];
            for (int index = 0; index < _entries.Length; index++)
            {
                var item = _entries[index];
                anchors.Add(Anchor(item.Start));
                anchors.Add(Anchor(item.End));
                targets[index] = new(item.Bookmark ?? item.Mark.Id, item.Start.ParagraphId, item.Start.Offset, item.Bookmark.HasValue);
            }
            (var anchored, _links) = MakeReferenceAnchors(document, targets, "Dir");
            return anchored;
        }

        internal CachedValue? Cache(TextField field, WordDirectoryCode options, WordAnchorLayout? layout)
        {
            var entries = new List<DirectoryPage>();
            TextBookmarkRange? scope = null;
            if (options.Scope is { } name && !_bookmarks.TryGetValue(name, out scope)) return null;
            var selectedParagraphs = scope is { TableColumns: not null }
                ? TextNavigation.TableBookmarkParagraphs(_document, scope).Select(paragraph => paragraph.Id).ToHashSet() : null;
            for (int index = 0; index < _entries.Length; index++)
            {
                _token.ThrowIfCancellationRequested();
                var item = _entries[index];
                if (!InScope(item.Mark.Position) || !Includes(item.Mark, options)) continue;
                if (layout is null || !layout.Locations.TryGetValue(Anchor(item.Start), out var first) ||
                    !layout.Locations.TryGetValue(Anchor(item.End), out var last))
                    return null;
                entries.Add(new(item, first, last, _links[index]));
            }

            var text = new StringBuilder();
            var links = ImmutableArray.CreateBuilder<ParagraphLink>();
            if (options.Kind == WordDirectoryKind.Index)
                WriteIndex(entries, 0);
            else if (entries.Count > 0)
            {
                if (options.Heading) Line(AuthorityCategories[options.Category - 1], 0);
                var titles = _entries.Select(item => item.Mark.Citation).OfType<WordAuthorityCitation>()
                    .Where(citation => citation.FullCitation is not null && CitationCategory(citation, _categories) == options.Category)
                    .GroupBy(citation => citation.ShortCitation, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First().FullCitation!, StringComparer.OrdinalIgnoreCase);
                foreach (var entry in entries.GroupBy(page =>
                {
                    var citation = page.Entry.Mark.Citation!;
                    return citation.FullCitation ?? titles.GetValueOrDefault(citation.ShortCitation) ?? citation.ShortCitation;
                }, options.Alphabetical).OrderBy(group => group.Key, options.Alphabetical))
                {
                    Line(entry.Key, 0);
                    WriteLocations(entry);
                }
            }

            return new(text.ToString(), links.ToImmutable(), ReplaceLinks: true);

            bool InScope(TextRangePoint position) => selectedParagraphs is not null
                ? selectedParagraphs.Contains(position.ParagraphId)
                : scope is null || Compare(position, scope.Start) >= 0 && Compare(position, scope.End) <= 0;

            void WriteIndex(IEnumerable<DirectoryPage> branch, int depth)
            {
                foreach (var group in branch.GroupBy(page => page.Entry.Mark.IndexEntry!.Levels[depth], options.Alphabetical)
                             .OrderBy(group => group.Key, options.Alphabetical))
                {
                    Line(group.Key, depth);
                    WriteLocations(group.Where(page => page.Entry.Mark.IndexEntry!.Levels.Length == depth + 1));
                    WriteIndex(group.Where(page => page.Entry.Mark.IndexEntry!.Levels.Length > depth + 1), depth + 1);
                }
            }

            void Line(string title, int depth)
            {
                _token.ThrowIfCancellationRequested();
                if (text.Length > 0) text.Append('\n');
                text.Append('\u2002', depth * 2).Append(title);
                CheckSize();
            }

            void WriteLocations(IEnumerable<DirectoryPage> occurrences)
            {
                var sorted = occurrences.OrderBy(page => page.First.Page).ThenBy(page => page.Last.Page)
                    .DistinctBy(page => page.Entry.Mark.IndexEntry?.CrossReference is { } cross
                        ? (0, 0, cross, (string?)null)
                        : (page.First.Page, page.Last.Page, (string?)null, page.Entry.MissingBookmark)).ToArray();
                if (options.Passim && sorted.Length >= 5)
                {
                    text.Append(options.EntrySeparator);
                    Link("passim", sorted[0]);
                    return;
                }
                for (int index = 0; index < sorted.Length; index++)
                {
                    var page = sorted[index];
                    string? reference = page.Entry.Mark.IndexEntry?.CrossReference;
                    text.Append(index > 0 ? options.PageSeparator
                        : reference is null ? options.EntrySeparator : options.CrossReferenceSeparator);
                    string label = reference ?? (page.Entry.MissingBookmark is { } missing ? $"未找到书签「{missing}」"
                        : page.First.Page == page.Last.Page ? Number(page.First.PageLabel)
                        : Number(page.First.PageLabel) + options.RangeSeparator + Number(page.Last.PageLabel));
                    Link(label, page);
                }
            }

            void Link(string label, DirectoryPage page)
            {
                if (links.Count == TextNavigation.MaximumPerParagraph)
                    throw new InvalidOperationException("目录链接数量超出单段限制，请使用书签分段生成。");
                links.Add(new(ContentsLinkId(field.Id, page.Entry.Mark.Id), text.Length, label.Length,
                    TextLinkKind.Bookmark, page.Link));
                text.Append(label);
                CheckSize();
            }

            void CheckSize()
            {
                if (text.Length > DocumentValidation.MaximumParagraphCharacters)
                    throw new InvalidOperationException("目录结果超出单段长度，请分段生成。");
            }

            static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
        }

        private bool Includes(WordDirectoryMark mark, WordDirectoryCode options) => options.Kind == WordDirectoryKind.Index
            ? mark.IndexEntry?.Identifier.Equals(options.Identifier, StringComparison.OrdinalIgnoreCase) == true
            : mark.Citation is { } citation && CitationCategory(citation, _categories) == options.Category;

        private int Compare(TextRangePoint a, TextRangePoint b)
        {
            int order = _paragraphOrder[a.ParagraphId].CompareTo(_paragraphOrder[b.ParagraphId]);
            return order == 0 ? a.Offset.CompareTo(b.Offset) : order;
        }

        private static WordLayoutAnchor Anchor(TextRangePoint point) => new(point.ParagraphId, point.Offset);
        private sealed record DirectoryEntry(WordDirectoryMark Mark, TextRangePoint Start, TextRangePoint End,
            Guid? Bookmark = null, string? MissingBookmark = null);
        private sealed record DirectoryPage(DirectoryEntry Entry, WordAnchorPage First, WordAnchorPage Last, string Link);
    }
}
