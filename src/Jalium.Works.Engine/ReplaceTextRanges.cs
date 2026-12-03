using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>An exact replacement addressed to a paragraph in the document's current revision.</summary>
public sealed record TextRangeReplacement(Guid ParagraphId, int Start, string Original, string Replacement);

/// <summary>Applies distinct, non-overlapping body or table text edits as one operation.</summary>
public sealed record ReplaceTextRanges(ImmutableArray<TextRangeReplacement> Replacements, string Author,
    DateTimeOffset At) : DocumentEdit
{
    internal const int MaximumRanges = 20_000;
    public override ImmutableArray<Guid> Targets => [.. Replacements.Select(range => range.ParagraphId).Distinct()];

    internal override OfficeDocument Apply(OfficeDocument document) => ApplyText(
        document as TextDocument ?? throw new InvalidOperationException("当前文档不支持文字替换。"), allowInsertions: false);

    internal TextDocument ApplyForReconciliation(TextDocument text) => ApplyText(text, allowInsertions: true);

    private TextDocument ApplyText(TextDocument text, bool allowInsertions)
    {
        if (Replacements.IsDefault || Replacements.Length > MaximumRanges || Replacements.Any(range => range is null) || !TextRevisions.IsAuthor(Author))
            throw new InvalidDataException("文字替换数量或作者无效。");
        if (Replacements.IsEmpty) return text;
        var originals = TextComments.Paragraphs(text).ToDictionary(paragraph => paragraph.Id);
        var operations = new Dictionary<Guid, TextRangeReplacement[]>();
        foreach (var group in Replacements.GroupBy(range => range.ParagraphId))
        {
            if (!originals.TryGetValue(group.Key, out var paragraph))
                throw new EditConflictException("替换位置的段落已经移除。");
            var ranges = group.OrderByDescending(range => range.Start).ToArray();
            string content = paragraph.Text;
            int previous = content.Length;
            long length = content.Length;
            foreach (var range in ranges)
            {
                if (range.Original is null || !allowInsertions && range.Original.Length == 0 || range.Replacement is null ||
                    !TextComments.ValidRange(content, range.Start, range.Original.Length) ||
                    range.Start + range.Original.Length > previous ||
                    !content.AsSpan(range.Start, range.Original.Length).SequenceEqual(range.Original))
                    throw new EditConflictException("文字替换范围重叠或已发生变化。");
                previous = range.Start;
                length += range.Replacement.Length - range.Original.Length;
                if (Blocked(text, paragraph, range, Author, At) is { } reason)
                    throw new InvalidOperationException(reason);
            }
            if (length > DocumentValidation.MaximumParagraphCharacters)
                throw new InvalidDataException("替换后的段落超出文字容量。");
            operations.Add(group.Key, ranges);
        }
        if (text.TrackTextRevisions || text.EditingProtection is { IsActive: true })
        {
            var edited = text;
            foreach (var (id, ranges) in operations)
            foreach (var range in ranges)
            {
                if (range.Original == range.Replacement) continue;
                var original = originals[id];
                edited = (TextDocument)CreateRevision(original, range, Author, At).ApplyChecked(edited);
            }
            return edited;
        }

        var changes = new Dictionary<Guid, List<TextCacheChange>>();
        var result = text with
        {
            Paragraphs = Map(text.Paragraphs, Rewrite),
            Tables = Map(text.Tables, table =>
            {
                var rows = Map(table.Rows, row =>
                {
                    var cells = Map(row.Cells, cell =>
                    {
                        var paragraphs = Map(cell.Paragraphs, Rewrite);
                        return paragraphs == cell.Paragraphs ? cell : cell with { Paragraphs = paragraphs };
                    });
                    return cells == row.Cells ? row : row with { Cells = cells };
                });
                return rows == table.Rows ? table : table with { Rows = rows };
            })
        };
        if (changes.Count == 0) return text;
        TextContentControls.CheckLocks(text, result.Paragraphs, result.Tables);
        return TextFieldCacheAnchors.Rebase(text, result, changes, detachConsumedComments: true);

        TextParagraph Rewrite(TextParagraph paragraph)
        {
            if (!operations.TryGetValue(paragraph.Id, out var ranges)) return paragraph;
            if (ranges.Length > 1 && paragraph.Runs is [{ Picture: null, Equation: null, ContentControl: null } run] &&
                paragraph.Fields.IsEmpty && paragraph.Links.IsEmpty && paragraph.Bookmarks.IsEmpty)
            {
                var buffer = new StringBuilder();
                var changesAt = new List<TextCacheChange>();
                int start = 0;
                for (int index = ranges.Length - 1; index >= 0; index--)
                {
                    var range = ranges[index];
                    if (range.Original == range.Replacement) continue;
                    buffer.Append(run.Text.AsSpan(start, range.Start - start)).Append(range.Replacement);
                    start = range.Start + range.Original.Length;
                    changesAt.Add(new(range.Start, range.Original.Length, range.Replacement.Length));
                }
                if (changesAt.Count == 0) return paragraph;
                changesAt.Reverse();
                changes.Add(paragraph.Id, changesAt);
                return paragraph with { Runs = [run with { Text = buffer.Append(run.Text.AsSpan(start)).ToString() }] };
            }
            foreach (var range in ranges)
            {
                if (range.Original == range.Replacement) continue;
                int end = range.Start + range.Original.Length;
                var runs = TextFields.ReplaceRuns(paragraph, range.Start, end, range.Replacement);
                paragraph = TextNavigation.ReplaceRunsAt(paragraph, runs, range.Start, end, range.Replacement.Length, preserveFields: true);
                if (!changes.TryGetValue(paragraph.Id, out var changesAt)) changes.Add(paragraph.Id, changesAt = []);
                changesAt.Add(new(range.Start, range.Original.Length, range.Replacement.Length));
            }
            return paragraph;
        }
    }

    internal static string? Blocked(TextDocument document, TextParagraph paragraph, TextRangeReplacement range, string author, DateTimeOffset at)
    {
        int start = range.Start, end = start + range.Original.Length;
        if (paragraph.Fields.Any(field => field.Length == 0 ? start < field.Start && field.Start < end :
                field.Start < end && start < field.Start + field.Length))
            return "匹配文字位于域结果中。";
        if (paragraph.Runs.Any(run => run.Picture is not null || run.Equation is not null || run.ContentControl is not null) &&
            TextNavigation.Segments(paragraph).Any(segment => segment.Run.Picture is not null
                ? start < segment.Offset && segment.Offset < end
                : (segment.Run.Equation is not null || segment.Run.ContentControl is not null) && start <= segment.Offset && segment.Offset < end))
            return "匹配文字跨越图片、公式或内容控件。";
        try
        {
            TextRevisions.EnsureSafe(document, paragraph, start, end, protectStructure: document.TrackTextRevisions);
            if (document.EditingProtection is { IsActive: true })
                TextEditingProtectionPolicy.CheckCommand(document, CreateRevision(paragraph, range, author, at));
            return null;
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException) { return error.Message; }
    }

    private static ReviseText CreateRevision(TextParagraph original, TextRangeReplacement range, string author, DateTimeOffset at)
    {
        var first = TextNavigation.Segments(original).First(item => item.Offset + item.Run.Text.Length > range.Start);
        return new(original.Id, range.Start, range.Original.Length,
            range.Replacement.Length == 0 ? [] : [new TextRun(range.Replacement, first.Run.Format)], author, at, Guid.NewGuid())
        { RespectTracking = true };
    }

    private static ImmutableArray<T> Map<T>(ImmutableArray<T> values, Func<T, T> rewrite) where T : class
    {
        ImmutableArray<T>.Builder? updated = null;
        for (int index = 0; index < values.Length; index++)
        {
            var next = rewrite(values[index]);
            if (!ReferenceEquals(next, values[index])) (updated ??= values.ToBuilder())[index] = next;
        }
        return updated?.MoveToImmutable() ?? values;
    }
}
