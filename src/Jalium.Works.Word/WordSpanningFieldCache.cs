using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    private sealed record FieldResultRow(string Text, ImmutableArray<ParagraphLink> Links, WordBibliographyRow? Bibliography = null);
    private sealed record FieldResultSlot(int Index, int From, int To, bool Keep);

    private static ILookup<Guid, (int Start, int End)> SpanningFieldSlices(TextDocument document)
    {
        var positions = document.Paragraphs.Select((paragraph, index) => (paragraph.Id, index))
            .ToDictionary(item => item.Id, item => item.index);
        var slices = new List<(Guid Paragraph, (int Start, int End) Area)>();
        foreach (var span in document.FieldSpans)
        {
            int first = positions[span.Start.ParagraphId], last = positions[span.End.ParagraphId];
            for (int index = first; index <= last; index++)
            {
                var paragraph = document.Paragraphs[index];
                slices.Add((paragraph.Id, (index == first ? span.Start.Offset : 0,
                    index == last ? span.End.Offset : paragraph.Text.Length)));
            }
        }
        return slices.ToLookup(item => item.Paragraph, item => item.Area);
    }

    private static TextDocument ReplaceSpanningCache(TextDocument document, TextFieldSpan span, CachedValue cache)
    {
        var paragraphs = document.Paragraphs;
        int first = DocumentValidation.FindIndex(paragraphs, paragraph => paragraph.Id == span.Start.ParagraphId);
        int last = DocumentValidation.FindIndex(paragraphs, paragraph => paragraph.Id == span.End.ParagraphId);
        if (first < 0 || first >= last) return document;

        var source = paragraphs[first..(last + 1)];
        var indices = source.Select((paragraph, index) => (paragraph.Id, Index: first + index))
            .ToDictionary(item => item.Id, item => item.Index);
        if (document.Tables.Any(table => table.ParentCellId is null && table.AfterParagraphId is { } after &&
                indices.TryGetValue(after, out int position) && position < last) ||
            document.Figures.Any(figure => indices.ContainsKey(figure.AnchorParagraphId)) ||
            document.Notes.Any(note => Inside(note.ParagraphId, note.Offset)) ||
            document.Revisions.Any(revision => Inside(revision.ParagraphId, revision.Start) ||
                Inside(revision.ParagraphId, revision.Start + revision.Length)) ||
            document.CommentThreads.Any(thread => thread.Anchor.CanLocate &&
                (Inside(thread.Anchor.ParagraphId, thread.Anchor.Start) ||
                    Inside(thread.Anchor.EndPoint.ParagraphId, thread.Anchor.EndPoint.Offset))))
            return document;

        var boundaries = document.SectionBreaks.Select(section => section.AfterParagraphId).ToHashSet();
        var slots = new List<FieldResultSlot>();
        for (int index = first; index <= last; index++)
        {
            var paragraph = paragraphs[index];
            string text = paragraph.Text;
            int from = index == first ? span.Start.Offset : 0, to = index == last ? span.End.Offset : text.Length;
            bool section = boundaries.Contains(paragraph.Id);
            bool keep = index == first || index == last || section;
            bool newResultOpening = index == first && span.Definition.Dirty && !section && text.Length == 0 &&
                WordFieldCode.Parse(span.Definition)?.Kind is WordFieldKind.Contents or WordFieldKind.Bibliography;
            if (keep && !newResultOpening && text.AsSpan(from, to - from).Trim().IsEmpty) continue;
            if (TextFields.OverlapsInlineObject(paragraph, new(span.Id, from, to - from, span.Definition))) return document;
            slots.Add(new(index, from, to, keep));
        }

        var lines = ResultRows(cache);
        FieldResultSlot? final = slots.LastOrDefault() is { Index: var indexOfSlot } slot && indexOfSlot == last ? slot : null;
        if (final is not null) slots.RemoveAt(slots.Count - 1);
        int linesBeforeEnd = final is null || lines.Length == 0 ? lines.Length : lines.Length - 1;
        var updated = new Dictionary<int, TextParagraph?>();
        var changes = new Dictionary<Guid, List<TextCacheChange>>();
        int consumed = 0;
        foreach (var position in slots)
        {
            if (consumed < linesBeforeEnd) Fill(position, lines[consumed++]);
            else if (position.Keep) Fill(position, Empty);
            else updated[position.Index] = null;
        }
        if (final is not null) Fill(final, lines.IsEmpty ? Empty : lines[^1]);

        int insertAfter = slots.Count == 0 ? first : slots[^1].Index;
        var additions = ImmutableArray.CreateBuilder<TextParagraph>();
        for (; consumed < linesBeforeEnd; consumed++) additions.Add(NewParagraph(lines[consumed]));
        var definition = span.Definition.Dirty ? span.Definition with { Dirty = false } : span.Definition;
        if (updated.Count == 0 && additions.Count == 0 && definition == span.Definition) return document;

        var result = ImmutableArray.CreateBuilder<TextParagraph>();
        for (int index = 0; index < paragraphs.Length; index++)
        {
            if (!updated.TryGetValue(index, out var paragraph)) paragraph = paragraphs[index];
            if (paragraph is not null) result.Add(paragraph);
            if (index == insertAfter) result.AddRange(additions);
        }
        var next = TextNavigation.RemapBookmarks(document, document with { Paragraphs = result.ToImmutable() }, changes);
        next = TextFieldSpans.Remap(document, next, changes);
        var field = next.FieldSpans.First(item => item.Id == span.Id) with { Start = span.Start, Definition = definition };
        return next with { FieldSpans = [.. next.FieldSpans.Select(item => item.Id == field.Id ? field : item)] };

        bool Inside(Guid id, int at) => indices.TryGetValue(id, out int index) &&
            (index != first || at >= span.Start.Offset) && (index != last || at < span.End.Offset);

        void Fill(FieldResultSlot position, FieldResultRow row)
        {
            var paragraph = paragraphs[position.Index];
            string old = paragraph.Text[position.From..position.To];
            if (row.Bibliography is null) row = PreserveRowIndent(paragraph, old, row);
            var links = paragraph.Links.Where(link => link.Start + link.Length <= position.From || link.Start >= position.To)
                .Concat(row.Links.Select(link => link with { Start = position.From + link.Start })).OrderBy(link => link.Start).ToImmutableArray();
            var next = paragraph;
            if (old != row.Text)
            {
                var (from, end, after) = TextNavigation.ChangedRange(old, row.Text);
                int start = position.From + from, stop = position.From + end;
                string replacement = row.Text[from..after];
                next = TextNavigation.ReplaceRunsAt(paragraph, TextFields.ReplaceRuns(paragraph, start, stop, replacement),
                    start, stop, replacement.Length);
                links = next.Links.Where(link => link.Start + link.Length <= position.From ||
                        link.Start >= position.From + row.Text.Length)
                    .Concat(row.Links.Select(link => link with { Start = position.From + link.Start }))
                    .OrderBy(link => link.Start).ToImmutableArray();
                changes.Add(paragraph.Id, [new(start, end - from, replacement.Length)]);
            }
            if (!next.Links.SequenceEqual(links)) next = next with { Links = links };
            if (row.Bibliography is { } bibliography) next = FormatBibliographyRow(next, position.From, bibliography);
            // Word rebuilds the nested fields of a generated directory along with its result.
            int endOffset = position.From + row.Text.Length;
            if (next.Fields.Any(field => TextFieldSpans.ContainsResult(field, position.From, endOffset)))
                next = next with { Fields = [.. next.Fields.Where(field => !TextFieldSpans.ContainsResult(field, position.From, endOffset))] };
            if (!ReferenceEquals(next, paragraph)) updated[position.Index] = next;
        }

        TextParagraph NewParagraph(FieldResultRow row)
        {
            // New rows inherit a directory paragraph's layout, never its anchors or list instance.
            var exemplar = slots.LastOrDefault(slot => !slot.Keep) is { } example ? paragraphs[example.Index] : null;
            var result = TextParagraph.Create(row.Text) with
            {
                StyleId = exemplar?.StyleId,
                Alignment = exemplar?.Alignment ?? ParagraphAlignment.Left,
                ExplicitAlignment = exemplar?.ExplicitAlignment ?? false,
                Layout = exemplar?.Layout ?? (row.Bibliography is not null ? paragraphs[first].Layout : null),
                Typography = exemplar?.Typography,
                Links = row.Links
            };
            return row.Bibliography is { } bibliography ? FormatBibliographyRow(result, 0, bibliography) : result;
        }
    }

    private static TextParagraph FormatBibliographyRow(TextParagraph paragraph, int offset, WordBibliographyRow row)
    {
        if (row.Text.Length == 0) return paragraph;
        int end = offset + row.Text.Length;
        int startItalic = offset + row.ItalicStart, endItalic = startItalic + row.ItalicLength;
        var runs = TextNavigation.Segments(paragraph, [offset, startItalic, endItalic, end]).Select(segment =>
        {
            var (at, run, _) = segment;
            if (at < offset || at >= end || run.Picture is not null) return run;
            bool italic = at >= startItalic && at < endItalic;
            return run.Format.Italic == italic ? run : run with
            {
                Format = run.Format with { Italic = italic, ExplicitOverrides = run.Format.ExplicitOverrides | TextFormatOverride.Italic }
            };
        }).ToImmutableArray();
        return paragraph.Runs.SequenceEqual(runs) ? paragraph : paragraph with { Runs = runs };
    }

    private static readonly FieldResultRow Empty = new("", []);

    private static ImmutableArray<FieldResultRow> ResultRows(CachedValue cache)
    {
        if (!cache.BibliographyRows.IsDefault) return [.. cache.BibliographyRows.Select(row => new FieldResultRow(row.Text, [], row))];
        if (cache.Text.Length == 0) return [];
        var lines = ImmutableArray.CreateBuilder<FieldResultRow>();
        int start = 0, nextLink = 0;
        foreach (string line in cache.Text.Split('\n'))
        {
            var links = ImmutableArray.CreateBuilder<ParagraphLink>();
            int end = start + line.Length;
            while (nextLink < cache.Links.Length && cache.Links[nextLink].Start < end)
            {
                var link = cache.Links[nextLink++];
                if (link.Start >= start && link.Start + link.Length <= end)
                    links.Add(link with { Start = link.Start - start });
            }
            lines.Add(new(line, links.ToImmutable()));
            start = end + 1;
        }
        return lines.ToImmutable();
    }

    private static FieldResultRow PreserveRowIndent(TextParagraph paragraph, string original, FieldResultRow row)
    {
        if (paragraph.StyleId is null || row.Text.Length == 0 || original.Trim().Length == 0) return row;
        int tabs = 0, spaces = 0;
        while (tabs < original.Length && original[tabs] == '\t') tabs++;
        while (spaces < row.Text.Length && row.Text[spaces] == '\u2002') spaces++;
        if (tabs == 0) return row;
        int delta = tabs - spaces;
        return new(original[..tabs] + row.Text[spaces..], [.. row.Links.Select(link => link with { Start = link.Start + delta })]);
    }
}
