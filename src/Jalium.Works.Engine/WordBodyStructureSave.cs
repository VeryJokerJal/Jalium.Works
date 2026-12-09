using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WordBodyStructureSave(ImmutableArray<WordParagraphInsertion> Insertions, ImmutableArray<int> Removals,
    ImmutableArray<int> SavedParagraphCounts, ImmutableArray<Guid> ParagraphIds,
    ImmutableArray<WordWrappedParagraphRemoval> WrappedRemovals)
{
    internal static WordBodyStructureSave? ForChanges(TextDocument before, TextDocument after, WordPackageLayout layout,
        Func<TextParagraph, TextParagraph, bool> collectContent, WordFieldSpanSave? spans)
    {
        int sourceCount = layout.Body.Sum(block => block.ParagraphCount);
        if (sourceCount != before.Paragraphs.Length && (sourceCount != 0 || before.Paragraphs.Length != 1))
            return null;

        var existing = before.Paragraphs.Take(sourceCount).Select(paragraph => paragraph.Id).ToHashSet();
        var retained = after.Paragraphs.Select(paragraph => paragraph.Id).ToHashSet();
        var insertions = ImmutableArray.CreateBuilder<WordParagraphInsertion>();
        var removals = ImmutableArray.CreateBuilder<int>();
        var wrappedRemovals = ImmutableArray.CreateBuilder<WordWrappedParagraphRemoval>();
        var counts = ImmutableArray.CreateBuilder<int>();
        int original = 0, edited = 0;

        for (int index = 0; index < layout.Body.Length; index++)
        {
            var block = layout.Body[index];
            if (block.FieldContainer && spans is not null)
            {
                if (!CollectWrapped(index, block.ParagraphCount)) return null;
                continue;
            }
            if (block.FinalSection && !InsertBefore(index)) return null;
            if (block.ParagraphCount == 1 && !retained.Contains(before.Paragraphs[original].Id))
            {
                if (!block.CanRemove || !layout.TextParagraphs.TryGetValue(before.Paragraphs[original].Id, out var source) ||
                    !source.CanRewriteRuns && !source.CanRewriteDirectoryCache && spans?.CanRemove(before.Paragraphs[original]) != true) return null;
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
            [.. after.Paragraphs.Select(paragraph => paragraph.Id)], wrappedRemovals.ToImmutable());

        bool CollectWrapped(int index, int count)
        {
            int saved = 0;
            for (int offset = 0; offset < count; offset++)
            {
                while (edited < after.Paragraphs.Length && !existing.Contains(after.Paragraphs[edited].Id))
                {
                    var paragraph = after.Paragraphs[edited++];
                    bool inField = spans!.CanInsert(paragraph);
                    if (!inField && offset != 0 || !AddInsertion(index, paragraph, inField ? offset : null)) return false;
                    if (inField) saved++;
                }
                var originalRow = before.Paragraphs[original++];
                if (!retained.Contains(originalRow.Id))
                {
                    if (!spans!.CanRemove(originalRow)) return false;
                    wrappedRemovals.Add(new(index, offset));
                    continue;
                }
                if (edited >= after.Paragraphs.Length || after.Paragraphs[edited].Id != originalRow.Id ||
                    !collectContent(originalRow, after.Paragraphs[edited++]))
                    return false;
                saved++;
            }
            counts.Add(saved);
            return true;
        }

        bool InsertBefore(int index)
        {
            while (edited < after.Paragraphs.Length && !existing.Contains(after.Paragraphs[edited].Id))
                if (!AddInsertion(index, after.Paragraphs[edited++], null)) return false;
            return true;
        }

        bool AddInsertion(int index, TextParagraph paragraph, int? wrappedOffset)
        {
            if (!OpenXmlFormat.CanWriteWordDirectory(paragraph) && spans?.CanInsert(paragraph) != true &&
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
            insertions.Add(new(index, paragraph, style, listId, wrappedOffset));
            if (wrappedOffset is null) counts.Add(1);
            return true;
        }
    }
}

internal sealed record WordParagraphInsertion(int BeforeBlock, TextParagraph Paragraph, string? Style, int? NativeListId, int? WrappedOffset);
internal sealed record WordWrappedParagraphRemoval(int Block, int Paragraph);
