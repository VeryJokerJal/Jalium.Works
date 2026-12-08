using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WordBodyStructureSave(ImmutableArray<WordParagraphInsertion> Insertions, ImmutableArray<int> Removals,
    ImmutableArray<int> SavedParagraphCounts, ImmutableArray<Guid> ParagraphIds)
{
    internal static WordBodyStructureSave? ForChanges(TextDocument before, TextDocument after, WordPackageLayout layout,
        Func<TextParagraph, TextParagraph, bool> collectContent)
    {
        int sourceCount = layout.Body.Sum(block => block.ParagraphCount);
        if (sourceCount != before.Paragraphs.Length && (sourceCount != 0 || before.Paragraphs.Length != 1))
            return null;

        var existing = before.Paragraphs.Take(sourceCount).Select(paragraph => paragraph.Id).ToHashSet();
        var retained = after.Paragraphs.Select(paragraph => paragraph.Id).ToHashSet();
        var insertions = ImmutableArray.CreateBuilder<WordParagraphInsertion>();
        var removals = ImmutableArray.CreateBuilder<int>();
        var counts = ImmutableArray.CreateBuilder<int>();
        int original = 0, edited = 0;

        for (int index = 0; index < layout.Body.Length; index++)
        {
            var block = layout.Body[index];
            if (block.FinalSection && !InsertBefore(index)) return null;
            if (block.ParagraphCount == 1 && !retained.Contains(before.Paragraphs[original].Id))
            {
                if (!block.CanRemove || !layout.TextParagraphs.TryGetValue(before.Paragraphs[original].Id, out var source) ||
                    !source.CanRewriteRuns && !source.CanRewriteDirectoryCache) return null;
                removals.Add(index);
                original++;
                continue;
            }
            if (block.ParagraphCount != 0 && !InsertBefore(index)) return null;

            // Wrapped content stays in its original XML container and keeps its full projected paragraph sequence.
            for (int offset = 0; offset < block.ParagraphCount; offset++)
            {
                var previous = before.Paragraphs[original++];
                if (edited >= after.Paragraphs.Length || after.Paragraphs[edited].Id != previous.Id ||
                    !collectContent(previous, after.Paragraphs[edited++]))
                    return null;
            }
            counts.Add(block.ParagraphCount);
        }
        if (!InsertBefore(layout.Body.Length) || edited != after.Paragraphs.Length)
            return null;

        return new(insertions.ToImmutable(), removals.ToImmutable(), counts.ToImmutable(),
            [.. after.Paragraphs.Select(paragraph => paragraph.Id)]);

        bool InsertBefore(int index)
        {
            while (edited < after.Paragraphs.Length && !existing.Contains(after.Paragraphs[edited].Id))
            {
                var paragraph = after.Paragraphs[edited++];
                if (!OpenXmlFormat.CanWriteWordDirectory(paragraph) &&
                    (!paragraph.Links.IsEmpty || !paragraph.Bookmarks.IsEmpty || !paragraph.Fields.IsEmpty ||
                        !WordBodySave.CanWriteRuns(paragraph.Runs))) return false;
                int? listId = paragraph.SuppressStyleNumbering ? 0 : null;
                if (paragraph.Numbering is { FromParagraphStyle: false } numbering)
                {
                    if (!layout.ListIds.TryGetValue(numbering.ListId, out int number)) return false;
                    listId = number;
                }
                string? style = OpenXmlFormat.WordParagraphStyleName(paragraph);
                if (style is not null && before.Styles?.ParagraphStyles.Any(definition => definition.Id == style) != true)
                    return false;
                insertions.Add(new(index, paragraph, style, listId));
                counts.Add(1);
            }
            return true;
        }
    }
}

internal sealed record WordParagraphInsertion(int BeforeBlock, TextParagraph Paragraph, string? Style, int? NativeListId);
