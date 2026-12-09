using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

internal sealed class WordReviewRows(WordReviewContent before, WordReviewContent after, string author, DateTimeOffset at,
    ImmutableArray<TextStructureRevision>.Builder revisions, CancellationToken token)
{
    private readonly HashSet<Guid> _ids = after.Document.Tables.SelectMany(table =>
        table.Rows.SelectMany(Ids).Prepend(table.Id)).Concat(after.Document.Paragraphs.Select(paragraph => paragraph.Id))
        .Concat(revisions.OfType<TextTableRowRevision>().Where(item => item.Removed is not null).SelectMany(item => Ids(item.Removed!))).ToHashSet();

    private long _characters = TextComments.Paragraphs(after.Document).Sum(Characters) +
        revisions.OfType<TextTableRowRevision>().Where(item => item.Removed is not null)
            .SelectMany(item => Paragraphs(item.Removed!)).Sum(Characters);
    private int _paragraphs = TextComments.Paragraphs(after.Document).Count() +
        revisions.OfType<TextTableRowRevision>().Where(item => item.Removed is not null).SelectMany(item => Paragraphs(item.Removed!)).Count();

    internal void Compare(TextTable previous, TextTable current, WordReviewAlignment.Match[] pairs,
        ImmutableArray<WordReviewChange>.Builder changes)
    {
        if (pairs.Length == previous.Rows.Length && pairs.Length == current.Rows.Length) return;
        var oldMatched = pairs.Select(pair => pair.Before).ToHashSet();
        var newMatched = pairs.Select(pair => pair.After).ToHashSet();
        var existing = revisions.OfType<TextTableRowRevision>().Where(item => item.TableId == current.Id).ToArray();
        bool ordered = pairs.Select(pair => pair.After).SequenceEqual(pairs.Select(pair => pair.After).Order());
        bool canRecord = ordered && pairs.Length > 0 && existing.Length == 0 &&
            previous.VerticalMerges.IsEmpty && current.VerticalMerges.IsEmpty &&
            previous.ColumnWidths.Length == current.ColumnWidths.Length;
        int archived = 0, nextPair = 0;
        for (int index = 0; index < previous.Rows.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (oldMatched.Contains(index)) { nextPair++; continue; }
            var row = previous.Rows[index];
            int relative = nextPair < pairs.Length ? pairs[nextPair].After : current.Rows.Length;
            var matching = existing.FirstOrDefault(item => item.Removed is { } saved &&
                (saved.Id == row.Id || WordReviewContent.SameTable(previous with { Rows = [row] }, previous with { Rows = [saved] })));
            bool tracked = matching is not null;
            if (canRecord && revisions.Count < TextRevisions.Maximum && archived + current.Rows.Length < 12_000 &&
                TextStructureRevisions.CanRemove(before.Document, previous, row) && Transfer(row) is { } removed)
            {
                revisions.Add(new TextTableRowRevision(Guid.NewGuid(), author, at, current.Id, row.Id, removed, relative + archived++));
                tracked = true;
            }
            changes.Add(new(WordReviewPart.TableStructure, DocumentChangeKind.Removed,
                before.Paragraph(row.Cells[0].Paragraphs[0], summary: $"删除第 {index + 1} 行"), null, tracked));
        }
        for (int index = 0; index < current.Rows.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (newMatched.Contains(index)) continue;
            var row = current.Rows[index];
            bool tracked = existing.Any(item => item.RowId == row.Id && item.Removed is null);
            if (canRecord && revisions.Count < TextRevisions.Maximum && TextStructureRevisions.CanRemove(after.Document, current, row))
            {
                revisions.Add(new TextTableRowRevision(Guid.NewGuid(), author, at, current.Id, row.Id));
                tracked = true;
            }
            changes.Add(new(WordReviewPart.TableStructure, DocumentChangeKind.Added, null,
                after.Paragraph(row.Cells[0].Paragraphs[0], summary: $"插入第 {index + 1} 行"), tracked));
        }
    }

    private TextTableRow? Transfer(TextTableRow row)
    {
        var ids = Ids(row).ToArray();
        if (ids.Any(_ids.Contains)) return null;
        var cells = ImmutableArray.CreateBuilder<TextTableCell>(row.Cells.Length);
        long characters = 0;
        int paragraphs = 0;
        foreach (var cell in row.Cells)
        {
            var content = ImmutableArray.CreateBuilder<TextParagraph>(cell.Paragraphs.Length);
            foreach (var paragraph in cell.Paragraphs)
            {
                if (before.TransferParagraphProperties(paragraph, paragraph.Id, after) is not { } properties ||
                    paragraph.Runs.Any(run => run.Format.CharacterStyleId is { } style &&
                        after.Document.Styles?.CharacterStyles.Any(item => item.Id == style) != true)) return null;
                content.Add(paragraph with { Numbering = properties.Numbering });
                characters += Characters(paragraph);
                paragraphs++;
            }
            cells.Add(cell with { Paragraphs = content.MoveToImmutable() });
        }
        if (_characters + characters > DocumentValidation.MaximumParagraphCharacters || _paragraphs + paragraphs > 100_000) return null;
        _ids.UnionWith(ids);
        _characters += characters;
        _paragraphs += paragraphs;
        return row with { Cells = cells.MoveToImmutable() };
    }

    private static IEnumerable<TextParagraph> Paragraphs(TextTableRow row) => row.Cells.SelectMany(cell => cell.Paragraphs);
    private static long Characters(TextParagraph paragraph) => paragraph.Runs.Sum(run => (long)run.Text.Length);
    private static IEnumerable<Guid> Ids(TextTableRow row) => row.Cells.SelectMany(cell => cell.Paragraphs.Select(item => item.Id).Prepend(cell.Id)).Prepend(row.Id);
}
