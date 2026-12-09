using System.Text;

namespace Jalium.Works.Engine;

internal sealed class TextCommentStory
{
    internal TextParagraph[] Paragraphs { get; }
    internal Dictionary<Guid, int> Index { get; }

    internal TextCommentStory(TextDocument document)
    {
        Paragraphs = [.. TextNavigation.Story(document)];
        Index = Paragraphs.Select((paragraph, index) => (paragraph.Id, index)).ToDictionary(item => item.Id, item => item.index);
    }

    internal bool Contains(TextRangePoint start, TextRangePoint end) =>
        Index.TryGetValue(start.ParagraphId, out int first) && Index.TryGetValue(end.ParagraphId, out int last) &&
        first <= last && (first != last || start.Offset <= end.Offset) &&
        TextComments.ValidRange(Paragraphs[first].Text, start.Offset, 0) &&
        TextComments.ValidRange(Paragraphs[last].Text, end.Offset, 0);

    internal (int Start, int Length)? Segment(TextCommentAnchor anchor, Guid paragraph)
    {
        if (!anchor.CanLocate) return null;
        if (anchor.End is not { } end) return anchor.ParagraphId == paragraph ? (anchor.Start, anchor.Length) : null;
        if (!Index.TryGetValue(paragraph, out int index) ||
            !Index.TryGetValue(anchor.ParagraphId, out int first) || !Index.TryGetValue(end.ParagraphId, out int last) ||
            index < first || index > last) return null;
        int start = index == first ? anchor.Start : 0;
        int stop = index == last ? end.Offset : Paragraphs[index].Text.Length;
        return (start, stop - start);
    }

    internal TextCommentAnchor? CreateAnchor(TextRangePoint start, TextRangePoint end)
    {
        if (!Contains(start, end)) return null;
        int first = Index[start.ParagraphId], last = Index[end.ParagraphId];
        if (first == last)
        {
            int length = end.Offset - start.Offset;
            return new(start.ParagraphId, start.Offset, length, TextComments.Quote(Paragraphs[first].Text, start.Offset, length));
        }

        var quote = new StringBuilder();
        for (int index = first; index <= last && quote.Length < TextComments.MaximumQuoteLength; index++)
        {
            if (index != first) quote.Append('\n');
            string text = Paragraphs[index].Text;
            int offset = index == first ? start.Offset : 0;
            int length = (index == last ? end.Offset : text.Length) - offset;
            int take = Math.Min(TextComments.MaximumQuoteLength - quote.Length, length);
            if (!TextNavigation.Boundary(text, offset + take)) take--;
            quote.Append(text.AsSpan(offset, take));
            if (take < length) break;
        }
        return new TextCommentAnchor(start.ParagraphId, start.Offset, 0, quote.ToString()).WithRange(start, end);
    }
}
