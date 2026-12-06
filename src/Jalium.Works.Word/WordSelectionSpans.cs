using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal readonly record struct WordParagraphSpan(int Start, int End);

internal static class WordSelectionSpans
{
    internal static Dictionary<Guid, List<WordParagraphSpan>> Project(WordPageTextLayout.TextSource source,
        WordPageTextSelection selection, CancellationToken token)
    {
        var byParagraph = new Dictionary<Guid, List<WordParagraphSpan>>();
        foreach (var range in selection.Ranges)
        {
            if (!source.Indices.TryGetValue(range.Start.ParagraphId, out int first) ||
                !source.Indices.TryGetValue(range.End.ParagraphId, out int last)) continue;
            var (startPoint, endPoint) = (range.Start, range.End);
            if (first > last || first == last && startPoint.Offset > endPoint.Offset)
                (first, last, startPoint, endPoint) = (last, first, endPoint, startPoint);
            for (int index = first; index <= last; index++)
            {
                token.ThrowIfCancellationRequested();
                var paragraph = source.Paragraphs[index];
                int length = paragraph.Runs.Sum(run => run.Text.Length);
                int start = index == first ? Math.Clamp(startPoint.Offset, 0, length) : 0;
                int end = index == last ? Math.Clamp(endPoint.Offset, 0, length) : length;
                if (start == end && (length != 0 || index == last)) continue;
                if (!byParagraph.TryGetValue(paragraph.Id, out var spans)) byParagraph.Add(paragraph.Id, spans = []);
                spans.Add(new(start, end));
            }
        }
        foreach (var spans in byParagraph.Values)
        {
            if (spans.Count < 2) continue;
            spans.Sort(static (left, right) => left.Start.CompareTo(right.Start));
            int count = 1;
            for (int index = 1; index < spans.Count; index++)
            {
                var next = spans[index];
                var previous = spans[count - 1];
                if (next.Start <= previous.End) spans[count - 1] = previous with { End = Math.Max(previous.End, next.End) };
                else spans[count++] = next;
            }
            spans.RemoveRange(count, spans.Count - count);
        }
        return byParagraph;
    }
}
