using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>A native generated field whose result extends across paragraphs in the main Word story.</summary>
public sealed record TextFieldSpan(Guid Id, TextRangePoint Start, TextRangePoint End, TextFieldDefinition Definition);

internal static class TextFieldSpans
{
    internal const int Maximum = 1024;

    internal static bool IsDirectoryInstruction(string code)
    {
        var source = code.AsSpan().TrimStart();
        int end = source.IndexOfAny(" \t\r\n");
        var operation = end < 0 ? source : source[..end];
        return operation.Equals("TOC", StringComparison.OrdinalIgnoreCase) ||
            operation.Equals("INDEX", StringComparison.OrdinalIgnoreCase) ||
            operation.Equals("TOA", StringComparison.OrdinalIgnoreCase) ||
            operation.Equals("BIBLIOGRAPHY", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ContainsResult(TextField field, int start, int end) =>
        field.Start >= start && field.Start + field.Length <= end &&
        (field.Length != 0 || field.Start > start && field.Start < end);

    internal static void Validate(TextDocument document)
    {
        var spans = document.FieldSpans;
        if (spans.IsDefault || spans.Length > Maximum) throw Invalid();
        if (spans.IsEmpty) return;
        var positions = new FieldStory(document.Paragraphs);
        var ids = new HashSet<Guid>();
        TextRangePoint? boundary = null;
        foreach (var field in spans)
        {
            if (field is null || field.Start is null || field.End is null || field.Id == Guid.Empty || !ids.Add(field.Id) ||
                field.Definition is not { HasResult: true, Arguments.IsEmpty: true, Code: { } code } ||
                code.Length > TextFields.MaximumCodeLength || !IsDirectoryInstruction(code) ||
                !positions.Contains(field) || boundary is not null && positions.Compare(boundary, field.Start) > 0)
                throw Invalid();
            try { XmlConvert.VerifyXmlChars(code); }
            catch (XmlException) { throw Invalid(); }
            boundary = field.End;
        }
    }

    internal static TextDocument Remap(TextDocument before, TextDocument after,
        IReadOnlyDictionary<Guid, List<TextCacheChange>>? exact = null)
    {
        if (before.FieldSpans.IsEmpty || before.Paragraphs == after.Paragraphs) return after;
        var old = new FieldStory(before.Paragraphs);
        var next = new FieldStory(after.Paragraphs);
        var changed = new Dictionary<Guid, TextCacheChange>();
        var mapped = before.FieldSpans.Select(field =>
        {
            var start = Map(field.Start, true);
            var end = Map(field.End, false);
            return start is null || end is null ? null : field with { Start = start, End = end };
        }).OfType<TextFieldSpan>().Where(next.Contains).OrderBy(field => next.Index(field.Start.ParagraphId))
            .ThenBy(field => field.Start.Offset);
        var retained = ImmutableArray.CreateBuilder<TextFieldSpan>();
        foreach (var field in mapped)
            if (retained.Count == 0 || next.Compare(retained[^1].End, field.Start) <= 0) retained.Add(field);
        return after.FieldSpans.SequenceEqual(retained) ? after : after with { FieldSpans = retained.ToImmutable() };

        TextRangePoint? Map(TextRangePoint point, bool opening)
        {
            if (next.Find(point.ParagraphId) is not { } edited) return null;
            if (old.Find(point.ParagraphId) is not { } prior || ReferenceEquals(prior, edited) || prior.Runs == edited.Runs)
                return point;
            int offset = point.Offset;
            if (exact?.TryGetValue(point.ParagraphId, out var changes) == true)
            {
                foreach (var change in changes) offset = MoveOffset(offset, change, opening);
                return point with { Offset = offset };
            }
            if (!changed.TryGetValue(point.ParagraphId, out var delta))
            {
                string oldText = prior.Text;
                string newText = edited.Text;
                if (oldText == newText) return point;
                var (start, end, replacementEnd) = TextNavigation.ChangedRange(oldText, newText);
                changed.Add(point.ParagraphId, delta = new(start, end - start, replacementEnd - start));
            }
            return point with { Offset = MoveOffset(offset, delta, opening) };
        }
    }

    private static int MoveOffset(int offset, TextCacheChange change, bool opening)
    {
        if (offset < change.Start || offset == change.Start && (change.OldLength > 0 || !opening)) return offset;
        if (offset >= change.End) return offset + change.NewLength - change.OldLength;
        return opening ? change.Start : change.Start + change.NewLength;
    }

    private static InvalidDataException Invalid() => new("正文多段域的标识、边界或域代码无效。");

    private sealed class FieldStory(ImmutableArray<TextParagraph> paragraphs)
    {
        private readonly Dictionary<Guid, int> _indices = paragraphs.Select((paragraph, index) => (paragraph.Id, index))
            .ToDictionary(item => item.Id, item => item.index);

        internal int Index(Guid id) => _indices.GetValueOrDefault(id, -1);
        internal TextParagraph? Find(Guid id) => _indices.TryGetValue(id, out int index) ? paragraphs[index] : null;

        internal int Compare(TextRangePoint first, TextRangePoint last)
        {
            int order = Index(first.ParagraphId).CompareTo(Index(last.ParagraphId));
            return order == 0 ? first.Offset.CompareTo(last.Offset) : order;
        }

        internal bool Contains(TextFieldSpan span) =>
            Find(span.Start.ParagraphId) is { } start && Find(span.End.ParagraphId) is { } end &&
            Index(start.Id) < Index(end.Id) && TextComments.ValidRange(start.Text, span.Start.Offset, 0) &&
            TextComments.ValidRange(end.Text, span.End.Offset, 0);
    }
}
