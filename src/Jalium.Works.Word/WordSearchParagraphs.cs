using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    private static IEnumerable<SearchRegion> SearchRegions(TextDocument document, WordSearchScope scope, bool across,
        CancellationToken token)
    {
        var tableAnchors = across ? document.Tables.Select(table => table.AfterParagraphId).ToHashSet() : null;
        var run = new List<SearchSource>();
        foreach (var source in SearchSources(document, scope))
        {
            token.ThrowIfCancellationRequested();
            if (run.Count != 0 && !CanJoin(run[^1], source))
            {
                yield return new(run, across);
                run.Clear();
            }
            run.Add(source);
        }
        if (run.Count != 0) yield return new(run, across);

        bool CanJoin(SearchSource left, SearchSource right) =>
            across && left.Paragraph is { } paragraph && right.Paragraph is not null &&
            left.Location.Story == right.Location.Story && left.Location.CellId == right.Location.CellId &&
            !tableAnchors!.Contains(paragraph.Id);
    }

    private sealed class SearchRegion
    {
        private readonly int[] _offsets;
        private readonly bool _marked;
        internal SearchSource[] Sources { get; }
        internal string Text { get; }

        internal SearchRegion(List<SearchSource> run, bool marked)
        {
            Sources = run.ToArray();
            _offsets = new int[Sources.Length];
            _marked = marked;
            if (Sources.Length == 1)
            {
                Text = DisplayText(Sources[0].Text);
                return;
            }

            var text = new StringBuilder();
            for (int index = 0; index < Sources.Length; index++)
            {
                if (index != 0) text.Append('\n');
                _offsets[index] = text.Length;
                text.Append(DisplayText(Sources[index].Text));
            }
            Text = text.ToString();
        }

        private string DisplayText(string text) => _marked ? text.Replace('\r', '\v').Replace('\n', '\v') : text;

        internal SearchHit Match(int first, int last)
        {
            int left = Locate(first), right = Locate(last);
            var source = Sources[left];
            var match = new WordSearchMatch(source.Location, first - _offsets[left], Text[first..last],
                Context(Text, Math.Max(0, first - 24), first, leading: true),
                Context(Text, last, Math.Min(Text.Length, last + 48), leading: false));
            if (left != right)
                match = match with { EndParagraph = new(Sources[right].Paragraph!.Id, last - _offsets[right]) };
            return new(source, match);
        }

        internal bool IsBoundary(int position, ref int[]? elements)
        {
            if (!Boundary(Text, position, ref elements)) return false;
            if (!_marked) return true;
            int fragment = Locate(position);
            int local = position - _offsets[fragment];
            string original = Sources[fragment].Text;
            return local == 0 || local == original.Length || original[local - 1] != '\r' || original[local] != '\n';
        }

        internal List<(int Start, int End)> FormatSpans(WordSearchFormat filter)
        {
            var spans = new List<(int Start, int End)>();
            for (int index = 0; index < Sources.Length; index++)
            {
                int offset = _offsets[index];
                foreach (var range in FormatRanges(Sources[index], filter))
                {
                    if (range.Start == 0 && index != 0 && spans.Count != 0 && spans[^1].End == offset - 1)
                        spans[^1] = (spans[^1].Start, offset + range.End);
                    else spans.Add((offset + range.Start, offset + range.End));
                }
            }
            return spans;
        }

        internal int ParagraphOffset(int index) => _offsets[index];

        private int Locate(int position)
        {
            int index = Array.BinarySearch(_offsets, position);
            return index >= 0 ? index : ~index - 1;
        }
    }

    private sealed class SearchParagraphSelection
    {
        private readonly record struct Span(int First, int Start, int Last, int End);

        private readonly Dictionary<Guid, int> _indices;
        private readonly ImmutableArray<Span> _spans;
        private int _next;

        private SearchParagraphSelection(TextDocument document, IEnumerable<WordTextRange> ranges, CancellationToken token)
        {
            var paragraphs = new WordPageTextLayout.TextSource(document, token);
            _indices = paragraphs.Indices;
            var spans = ImmutableArray.CreateBuilder<Span>();
            foreach (var range in ranges)
            {
                token.ThrowIfCancellationRequested();
                if (range.Start is not { } start || range.End is not { } end ||
                    !_indices.TryGetValue(start.ParagraphId, out int first) ||
                    !_indices.TryGetValue(end.ParagraphId, out int last) ||
                    (first, start.Offset).CompareTo((last, end.Offset)) > 0 ||
                    !ContainsBoundary(paragraphs.Paragraphs[first], start.Offset) ||
                    !ContainsBoundary(paragraphs.Paragraphs[last], end.Offset))
                    throw new ArgumentException("所选文字范围无效。", nameof(ranges));
                spans.Add(new(first, start.Offset, last, end.Offset));
            }
            _spans = spans.ToImmutable();

            static bool ContainsBoundary(TextParagraph paragraph, int offset)
            {
                string text = paragraph.Text;
                int[]? elements = null;
                return (uint)offset <= (uint)text.Length && Boundary(text, offset, ref elements);
            }
        }

        internal static SearchParagraphSelection? Create(TextDocument document, WordSearchOptions options, CancellationToken token) =>
            options.PageSelection is { } page ? new(document, page.Ranges, token) :
            options.Selection is { } range ? new(document, [new(range.Start, range.End)], token) : null;

        internal IEnumerable<WordParagraphSpan> Intersect(SearchRegion region)
        {
            if (region.Sources[0].Paragraph is not { } firstParagraph) yield break;
            int first = _indices[firstParagraph.Id], last = _indices[region.Sources[^1].Paragraph!.Id];
            while (_next < _spans.Length && _spans[_next].Last < first) _next++;

            WordParagraphSpan? pending = null;
            for (int index = _next; index < _spans.Length && _spans[index].First <= last; index++)
            {
                var selection = _spans[index];
                int start = selection.First < first ? 0 : region.ParagraphOffset(selection.First - first) + selection.Start;
                int end = selection.Last > last ? region.Text.Length : region.ParagraphOffset(selection.Last - first) + selection.End;
                if (start >= end) continue;
                if (pending is { } previous)
                {
                    if (start <= previous.End)
                    {
                        pending = previous with { End = Math.Max(previous.End, end) };
                        continue;
                    }
                    yield return previous;
                }
                pending = new(start, end);
            }
            if (pending is { } lastSpan) yield return lastSpan;
        }
    }

    private static string DecodeBreakCodes(string input)
    {
        input = input.ReplaceLineEndings("\n");
        if (!input.Contains('^')) return input;

        var decoded = new StringBuilder(input.Length);
        for (int index = 0; index < input.Length; index++)
        {
            if (input[index] != '^' || index + 1 >= input.Length)
            {
                decoded.Append(input[index]);
                continue;
            }
            switch (input[index + 1])
            {
                case '^': decoded.Append('^'); index++; break;
                case 'p': decoded.Append('\n'); index++; break;
                case 'l': decoded.Append('\v'); index++; break;
                case '1' when index + 2 < input.Length && input[index + 2] is '1' or '3':
                    decoded.Append(input[index + 2] == '3' ? '\n' : '\v');
                    index += 2;
                    break;
                default: decoded.Append('^'); break;
            }
        }
        return decoded.ToString();
    }
}
