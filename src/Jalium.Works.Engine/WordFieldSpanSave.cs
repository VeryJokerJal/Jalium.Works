using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WordFieldSpanSlice(TextFieldSpan Field, int Start, int End);
internal sealed record WordFieldSpanParagraphChange(int Position, TextParagraph Before, TextParagraph After,
    ImmutableArray<WordFieldSpanSlice> OldSlices, ImmutableArray<WordFieldSpanSlice> CurrentSlices);

internal sealed class WordFieldSpanSave
{
    private readonly Dictionary<Guid, ImmutableArray<WordFieldSpanSlice>> _oldRows, _newRows;
    private readonly bool _canPatch;

    private WordFieldSpanSave(TextDocument before, TextDocument after, bool canPatch)
    {
        Before = before.FieldSpans;
        After = after.FieldSpans;
        _oldRows = Project(before);
        _newRows = Project(after);
        _canPatch = canPatch;
    }

    internal ImmutableArray<TextFieldSpan> Before { get; }
    internal ImmutableArray<TextFieldSpan> After { get; }
    internal List<WordFieldSpanParagraphChange> Paragraphs { get; } = [];

    internal static bool SameFields(ImmutableArray<TextFieldSpan> before, ImmutableArray<TextFieldSpan> after) =>
        before.Length == after.Length && before.Zip(after).All(pair => pair.First.Id == pair.Second.Id &&
            pair.First.Start.ParagraphId == pair.Second.Start.ParagraphId && pair.First.End.ParagraphId == pair.Second.End.ParagraphId &&
            pair.First.Definition with { Dirty = pair.Second.Definition.Dirty } == pair.Second.Definition);

    internal static WordFieldSpanSave? Create(TextDocument before, TextDocument after, bool canPatch) =>
        before.FieldSpans.IsEmpty && after.FieldSpans.IsEmpty ? null : new(before, after, canPatch);

    internal bool Covers(Guid paragraph) => _oldRows.ContainsKey(paragraph) || _newRows.ContainsKey(paragraph);

    internal bool CanInsert(TextParagraph paragraph) => _canPatch &&
        _newRows.TryGetValue(paragraph.Id, out var slices) && FullResult(paragraph, slices) &&
        paragraph.Bookmarks.IsEmpty && paragraph.Fields.IsEmpty && paragraph.Links.All(link => link.Kind == TextLinkKind.Bookmark) &&
        WordBodySave.CanWriteRuns(paragraph.Runs);

    internal bool CanRemove(TextParagraph paragraph) => _canPatch &&
        _oldRows.TryGetValue(paragraph.Id, out var slices) && FullResult(paragraph, slices) &&
        paragraph.Bookmarks.IsEmpty && WordBodySave.CanWriteRuns(paragraph.Runs);

    internal bool Collect(TextParagraph before, TextParagraph after, WordSourceParagraph source)
    {
        if (!_canPatch || !_oldRows.TryGetValue(before.Id, out var oldSlices) ||
            !_newRows.TryGetValue(after.Id, out var currentSlices) ||
            !oldSlices.Select(slice => slice.Field.Id).SequenceEqual(currentSlices.Select(slice => slice.Field.Id)) ||
            after with { Runs = before.Runs, Links = before.Links, Fields = before.Fields, Bookmarks = before.Bookmarks } != before ||
            !WordBodySave.CanWriteRuns(after.Runs) ||
            !OutsideFields(before, oldSlices).Select(FieldIdentity).SequenceEqual(OutsideFields(after, currentSlices).Select(FieldIdentity)) ||
            !OutsideLinks(before, oldSlices).Select(LinkIdentity).SequenceEqual(OutsideLinks(after, currentSlices).Select(LinkIdentity)) ||
            before.Bookmarks.Any(bookmark => !after.Bookmarks.Any(current => current.Id == bookmark.Id && current.Name == bookmark.Name)) ||
            after.Bookmarks.Where(bookmark => !before.Bookmarks.Any(old => old.Id == bookmark.Id))
                .Any(bookmark => bookmark.Length != 0 || bookmark.End is not null || !Gaps(after.Text.Length, currentSlices)
                    .Any(gap => bookmark.Start >= gap.Start && bookmark.Start <= gap.End)))
            return false;

        var beforeGaps = Gaps(before.Text.Length, oldSlices);
        var afterGaps = Gaps(after.Text.Length, currentSlices);
        foreach (var (lo, hi) in beforeGaps.Zip(afterGaps))
        {
            var prior = GappedText(before, lo.Start, lo.End);
            var current = GappedText(after, hi.Start, hi.End);
            if (prior.SequenceEqual(current)) continue;
            if (prior.Length == 0 || current.Length > 0 && !prior.Select(run => run.Format).SequenceEqual(current.Select(run => run.Format)) ||
                prior.Any(run => !Literal(run.Text)) || current.Any(run => !Literal(run.Text)))
                return false;
        }
        Paragraphs.Add(new(source.Position, before, after, oldSlices, currentSlices));
        return true;
    }

    internal static (int Start, int End)[] Gaps(int length, ImmutableArray<WordFieldSpanSlice> slices)
    {
        var values = new (int Start, int End)[slices.Length + 1];
        int cursor = 0;
        for (int index = 0; index < slices.Length; index++)
        {
            values[index] = (cursor, slices[index].Start);
            cursor = slices[index].End;
        }
        values[^1] = (cursor, length);
        return values;
    }

    private static bool FullResult(TextParagraph paragraph, ImmutableArray<WordFieldSpanSlice> slices) =>
        slices is [var piece] && piece.Start == 0 && piece.End == paragraph.Text.Length &&
        piece.Field.Start.ParagraphId != paragraph.Id && piece.Field.End.ParagraphId != paragraph.Id;

    private static IEnumerable<TextField> OutsideFields(TextParagraph paragraph, ImmutableArray<WordFieldSpanSlice> slices) =>
        paragraph.Fields.Where(field => !slices.Any(slice => TextFieldSpans.ContainsResult(field, slice.Start, slice.End)));

    private static IEnumerable<ParagraphLink> OutsideLinks(TextParagraph paragraph, ImmutableArray<WordFieldSpanSlice> slices) =>
        paragraph.Links.Where(link => !slices.Any(slice => link.Start >= slice.Start && link.Start + link.Length <= slice.End));

    private static (Guid, TextFieldDefinition) FieldIdentity(TextField field) => (field.Id, field.Definition);
    private static (Guid, TextLinkKind, string, string?, string?) LinkIdentity(ParagraphLink link) =>
        (link.Id, link.Kind, link.Target, link.TargetAnchor, link.ScreenTip);

    private static bool Literal(string text) => text.IndexOfAny(['\t', '\n', '\r', TextParagraphPagination.PageBreak, TextColumnLayout.Break]) < 0;

    private static WordTextGroup[] GappedText(TextParagraph paragraph, int start, int end)
    {
        var builder = new List<WordTextGroup>();
        foreach (var (offset, run, _) in TextNavigation.Segments(paragraph, [start, end]))
        {
            if (offset < start || offset >= end || run.Text.Length == 0) continue;
            if (builder.Count > 0 && builder[^1].Format == run.Format)
                builder[^1] = builder[^1] with { Text = builder[^1].Text + run.Text };
            else builder.Add(new(run.Format, run.Text));
        }
        return builder.ToArray();
    }

    private static Dictionary<Guid, ImmutableArray<WordFieldSpanSlice>> Project(TextDocument document)
    {
        var paragraphs = document.Paragraphs;
        var order = paragraphs.Select((paragraph, index) => (paragraph.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var result = new Dictionary<Guid, List<WordFieldSpanSlice>>();
        foreach (var field in document.FieldSpans)
        {
            int first = order[field.Start.ParagraphId], last = order[field.End.ParagraphId];
            for (int index = first; index <= last; index++)
            {
                var paragraph = paragraphs[index];
                var piece = new WordFieldSpanSlice(field, index == first ? field.Start.Offset : 0,
                    index == last ? field.End.Offset : paragraph.Text.Length);
                if (!result.TryGetValue(paragraph.Id, out var rows)) result.Add(paragraph.Id, rows = []);
                rows.Add(piece);
            }
        }
        return result.ToDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray());
    }
}
