using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>A body heading and the paragraphs up to the next heading at the same or an enclosing level.</summary>
public sealed record WordChapter(Guid HeadingId, Guid? ParentHeadingId, string Title, int Level,
    int FirstParagraphIndex, int ParagraphCount, int DeepestLevel)
{
    internal int End => FirstParagraphIndex + ParagraphCount;
}

public static partial class WordSdk
{
    /// <summary>Reads body chapters in document order. Offsets are zero-based paragraph indexes in the specified revision.</summary>
    public static ImmutableArray<WordChapter> GetChapters(WorksSession session, long? revision = null) =>
        ChapterRanges(GetDocument(session, revision));

    /// <summary>Moves a chapter and its descendants to either side of a sibling in one revision.</summary>
    public static Task<WordFieldUpdate> MoveChapterAsync(WorksSession session, Guid headingId, Guid siblingHeadingId,
        bool before, CancellationToken cancellationToken = default) =>
        RunStructureEditAsync(session, source => MoveChapter(source, headingId, siblingHeadingId, before), cancellationToken);

    /// <summary>Sets a heading level from one through nine and shifts its descendant headings by the same amount.</summary>
    public static Task<WordFieldUpdate> SetChapterLevelAsync(WorksSession session, Guid headingId, int level,
        CancellationToken cancellationToken = default) =>
        RunStructureEditAsync(session, source => ChangeChapterLevel(source, headingId, level), cancellationToken);

    internal static int HeadingLevel(TextParagraph paragraph, TextStyleResolver styles) =>
        paragraph.OutlineLevel ?? styles.ForParagraph(paragraph).OutlineLevel ?? (paragraph.Role switch
    {
        ParagraphRole.Heading => 1, ParagraphRole.Subheading => 2, _ => 0
    });

    internal static ImmutableArray<WordChapter> ChapterRanges(TextDocument document)
    {
        var ranges = new List<WordChapter>();
        var open = new Stack<int>();
        var styles = new TextStyleResolver(document.Styles);
        for (int index = 0; index < document.Paragraphs.Length; index++)
        {
            var paragraph = document.Paragraphs[index];
            int level = HeadingLevel(paragraph, styles);
            if (level is < 1 or > 9) continue;
            while (open.TryPeek(out int active) && ranges[active].Level >= level) Close(index);
            Guid? parent = open.TryPeek(out int current) ? ranges[current].HeadingId : null;
            open.Push(ranges.Count);
            ranges.Add(new(paragraph.Id, parent, paragraph.Text, level, index, 0, level));
        }
        while (open.Count != 0) Close(document.Paragraphs.Length);
        return [.. ranges];

        void Close(int end)
        {
            int closing = open.Pop();
            var item = ranges[closing];
            ranges[closing] = item with { ParagraphCount = end - item.FirstParagraphIndex };
            if (open.TryPeek(out int enclosing) && ranges[enclosing].DeepestLevel < item.DeepestLevel)
                ranges[enclosing] = ranges[enclosing] with { DeepestLevel = item.DeepestLevel };
        }
    }

    internal static StructureEdit MoveChapter(DocumentSnapshot source, Guid headingId, Guid siblingHeadingId, bool before)
    {
        var document = ChapterDocument(source);
        var chapters = ChapterRanges(document);
        var chapter = RequireChapter(chapters, headingId);
        var sibling = RequireChapter(chapters, siblingHeadingId);
        if (chapter.HeadingId == sibling.HeadingId || chapter.ParentHeadingId != sibling.ParentHeadingId || chapter.Level != sibling.Level)
            throw new InvalidOperationException("请选择同层的相邻章节或同级目标标题。");

        int target = before ? sibling.FirstParagraphIndex : sibling.End;
        if (target == chapter.FirstParagraphIndex || target == chapter.End) return new(source, headingId);
        var paragraphs = document.Paragraphs;
        var moving = paragraphs.AsSpan(chapter.FirstParagraphIndex, chapter.ParagraphCount).ToArray();
        var ordered = paragraphs.RemoveRange(chapter.FirstParagraphIndex, chapter.ParagraphCount)
            .InsertRange(target > chapter.FirstParagraphIndex ? target - chapter.ParagraphCount : target, moving);
        var positions = ordered.Select((paragraph, index) => (paragraph.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index);
        var tables = document.Tables.OrderBy(table => table.ParentCellId is not null ? int.MaxValue :
            table.AfterParagraphId is { } anchor ? positions[anchor] : -1).ToImmutableArray();
        return new(source with { Document = TextSections.AfterBodyEdit(document with { Tables = tables }, ordered) }, headingId);
    }

    internal static StructureEdit ChangeChapterLevel(DocumentSnapshot source, Guid headingId, int level)
    {
        var document = ChapterDocument(source);
        var chapter = RequireChapter(ChapterRanges(document), headingId);
        int delta = level - chapter.Level;
        if (level is < 1 or > 9 || chapter.DeepestLevel + delta > 9)
            throw new ArgumentOutOfRangeException(nameof(level), "标题层级须在 1–9 级之间。");
        if (delta == 0) return new(source, headingId);

        var paragraphs = document.Paragraphs.ToBuilder();
        var styles = new TextStyleResolver(document.Styles);
        for (int index = chapter.FirstParagraphIndex; index < chapter.End; index++)
        {
            var paragraph = paragraphs[index];
            int previous = HeadingLevel(paragraph, styles);
            if (previous == 0) continue;
            int shifted = previous + delta;
            paragraphs[index] = paragraph with
            {
                Role = shifted == 1 ? ParagraphRole.Heading : ParagraphRole.Subheading,
                OutlineLevel = shifted
            };
        }
        return new(source with { Document = document with { Paragraphs = paragraphs.MoveToImmutable() } }, headingId);
    }

    private static WordChapter RequireChapter(ImmutableArray<WordChapter> chapters, Guid id) =>
        chapters.FirstOrDefault(item => item.HeadingId == id) ?? throw new ArgumentException("找不到正文标题。", nameof(id));

    private static TextDocument ChapterDocument(DocumentSnapshot source) =>
        source.Document as TextDocument ?? throw new ArgumentException("仅文字文档支持章节编辑。", nameof(source));
}

internal static class WordChapterFolds
{
    internal static Dictionary<Guid, Guid> Owners(ImmutableArray<TextParagraph> paragraphs,
        ImmutableArray<WordChapter> chapters, IReadOnlySet<Guid> folded)
    {
        if (folded.Count == 0) return [];
        var owners = new Dictionary<Guid, Guid>();
        int visibleAgain = 0;
        foreach (var chapter in chapters)
        {
            if (chapter.FirstParagraphIndex < visibleAgain || !folded.Contains(chapter.HeadingId)) continue;
            visibleAgain = chapter.End;
            for (int index = chapter.FirstParagraphIndex + 1; index < visibleAgain; index++)
                owners.Add(paragraphs[index].Id, chapter.HeadingId);
        }
        return owners;
    }

    // The editor's visible blocks omit folded ranges. Merge original hidden paragraphs back into
    // the transaction even if the selected heading was deleted by a visible-text edit.
    internal static ImmutableArray<TextParagraph> Restore(ImmutableArray<TextParagraph> original,
        ImmutableArray<TextParagraph> visible, IReadOnlyDictionary<Guid, Guid> owners)
    {
        if (owners.Count == 0) return visible;
        var retained = visible.Select(item => item.Id).ToHashSet();
        var before = new Dictionary<Guid, List<TextParagraph>>();
        var after = new Dictionary<Guid, List<TextParagraph>>();
        var unplaced = new List<TextParagraph>();
        foreach (var paragraph in original)
        {
            if (owners.TryGetValue(paragraph.Id, out Guid owner))
            {
                if (retained.Contains(owner)) GetList(after, owner).Add(paragraph);
                else unplaced.Add(paragraph);
            }
            else if (unplaced.Count != 0 && retained.Contains(paragraph.Id))
            {
                GetList(before, paragraph.Id).AddRange(unplaced);
                unplaced.Clear();
            }
        }
        var result = ImmutableArray.CreateBuilder<TextParagraph>(visible.Length + owners.Count);
        foreach (var paragraph in visible)
        {
            if (before.TryGetValue(paragraph.Id, out var earlier)) result.AddRange(earlier);
            result.Add(paragraph);
            if (after.TryGetValue(paragraph.Id, out var later)) result.AddRange(later);
        }
        result.AddRange(unplaced);
        return result.MoveToImmutable();

        static List<TextParagraph> GetList(Dictionary<Guid, List<TextParagraph>> items, Guid id)
        {
            if (!items.TryGetValue(id, out var list)) items.Add(id, list = []);
            return list;
        }
    }
}
