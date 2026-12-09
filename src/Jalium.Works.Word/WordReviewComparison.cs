using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

internal static class WordReviewComparison
{
    internal static WordVersionComparison Build(WordReviewVersion original, WordReviewVersion revised, WordReviewOptions options,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var before = new WordReviewContent(original.Document);
        var after = new WordReviewContent(revised.Document);
        var changes = ImmutableArray.CreateBuilder<WordReviewChange>();
        var revisions = after.Document.Revisions.ToBuilder();
        var structure = after.Document.StructureRevisions.ToBuilder();
        var formats = structure.OfType<TextParagraphFormatRevision>().ToDictionary(item => item.ParagraphId);
        var started = options.At ?? DateTimeOffset.UtcNow;
        var rowReview = new WordReviewRows(before, after, options.IncomingAuthor, started, structure, token);
        long stored = revisions.Sum(item => (long)TextRevisions.RunText(item.PreviousRuns).Length);
        var paragraphs = WordReviewAlignment.Paragraphs(before.Document.Paragraphs, after.Document.Paragraphs, token);
        CompareParagraphs(before.Document.Paragraphs, after.Document.Paragraphs, paragraphs);
        var bodyMap = paragraphs.ToDictionary(pair => before.Document.Paragraphs[pair.Before].Id,
            pair => after.Document.Paragraphs[pair.After].Id);

        var oldTables = before.Document.Tables;
        var newTables = after.Document.Tables;
        var tables = WordReviewAlignment.Tables(oldTables, newTables, token);
        CompareList(oldTables, newTables, tables, WordReviewPart.TableStructure, item => before.Table(item), item => after.Table(item), CompareTable);
        var oldIds = bodyMap.ToDictionary(item => item.Value, item => item.Key);
        if (!WordReviewContent.Same(before.Settings(), after.Settings(id => oldIds.GetValueOrDefault(id, id))) ||
            !SameAssets(before.Document, after.Document))
            changes.Add(new(WordReviewPart.DocumentLayout, DocumentChangeKind.Modified, before.DocumentLayout(), after.DocumentLayout()));
        if (!before.Document.CommentThreads.SequenceEqual(after.Document.CommentThreads))
            changes.Add(new(WordReviewPart.Comment, DocumentChangeKind.Modified,
                before.DocumentLayout() with { Summary = $"{before.Document.CommentThreads.Length} 个批注线程" },
                after.DocumentLayout() with { Summary = $"{after.Document.CommentThreads.Length} 个批注线程" }));
        var copy = after.Document with { Revisions = revisions.ToImmutable(), StructureRevisions = structure.ToImmutable(), TrackTextRevisions = false };
        TextRevisions.Validate(copy);
        TextStructureRevisions.Validate(copy);
        return new(original, revised, new("比较结果", copy), changes.ToImmutable());

        void CompareParagraphs(ImmutableArray<TextParagraph> oldParagraphs, ImmutableArray<TextParagraph> newParagraphs,
            WordReviewAlignment.Match[] pairs) =>
            CompareList(oldParagraphs, newParagraphs, pairs, WordReviewPart.ParagraphStructure,
                item => before.Paragraph(item), item => after.Paragraph(item), CompareParagraph);

        void CompareParagraph(TextParagraph previous, TextParagraph current)
        {
            bool format = !WordReviewContent.Same(before.ParagraphProperties(previous), after.ParagraphProperties(current));
            if (format ||
                (!WordReviewInline.IsPlain(previous) || !WordReviewInline.IsPlain(current)) &&
                    !WordReviewContent.Same(WordReviewContent.ParagraphValue(previous), WordReviewContent.ParagraphValue(current)))
            {
                bool tracked = false;
                if (format && before.TransferParagraphProperties(previous, current.Id, after) is { } properties)
                {
                    if (formats.TryGetValue(current.Id, out var existing))
                        tracked = TextStructureRevisions.SameProperties(existing.Previous, properties);
                    else if (structure.Count < TextRevisions.Maximum)
                    {
                        structure.Add(new TextParagraphFormatRevision(Guid.NewGuid(), options.IncomingAuthor, started, properties));
                        tracked = true;
                    }
                }
                changes.Add(new(WordReviewPart.ParagraphFormat, DocumentChangeKind.Modified, before.Paragraph(previous), after.Paragraph(current), tracked));
            }
            foreach (var change in WordReviewInline.Find(previous, current))
            {
                token.ThrowIfCancellationRequested();
                var part = change.Format ? WordReviewPart.CharacterFormat : WordReviewPart.Text;
                int slots = change.Format || change.Length == 0 || change.RevisedLength == 0 ? 1 : 2;
                bool tracked = revisions.Count + slots <= TextRevisions.Maximum && stored + change.Length <= 2_000_000 &&
                    WordReviewInline.CanRecord(after.Document, previous, current, change);
                if (tracked)
                {
                    revisions.AddRange(WordReviewInline.Create(previous, current.Id, change, change.RevisedStart, options.IncomingAuthor, started, []));
                    stored += change.Length;
                }
                bool existing = WordReviewInline.ExistingOverlap(after.Document, current.Id, change.RevisedStart, change.RevisedLength);
                changes.Add(new(part, DocumentChangeKind.Modified,
                    before.Paragraph(previous, change.Start, change.Length, change.Format
                        ? WordReviewContent.Format(TextRevisions.Slice(previous.Runs, change.Start, change.Length)) : null),
                    after.Paragraph(current, change.RevisedStart, change.RevisedLength,
                        change.Format ? WordReviewContent.Format(change.Runs) : null), tracked || existing));
            }
        }

        void CompareTable(TextTable previous, TextTable current)
        {
            if (previous.ParentCellId is null && current.ParentCellId is null &&
                (previous.AfterParagraphId is null && current.AfterParagraphId is not null ||
                    previous.AfterParagraphId is { } anchor && bodyMap.TryGetValue(anchor, out var expected) && current.AfterParagraphId != expected))
                changes.Add(new(WordReviewPart.TableStructure, DocumentChangeKind.Moved, before.Table(previous), after.Table(current)));
            var rows = WordReviewAlignment.Rows(previous.Rows, current.Rows, token);
            if (previous.ColumnWidths.Length != current.ColumnWidths.Length || !previous.VerticalMerges.SequenceEqual(current.VerticalMerges) ||
                rows.Any(pair => !previous.Rows[pair.Before].Cells.Select(cell => cell.ColumnSpan)
                    .SequenceEqual(current.Rows[pair.After].Cells.Select(cell => cell.ColumnSpan))))
                changes.Add(new(WordReviewPart.TableStructure, DocumentChangeKind.Modified, before.Table(previous), after.Table(current)));
            if (!WordReviewContent.Same(WordReviewContent.TableProperties(previous), WordReviewContent.TableProperties(current)))
                changes.Add(new(WordReviewPart.TableFormat, DocumentChangeKind.Modified, before.Table(previous), after.Table(current)));
            rowReview.Compare(previous, current, rows, changes);
            foreach (var pair in rows)
            {
                var oldRow = previous.Rows[pair.Before];
                var newRow = current.Rows[pair.After];
                if (!WordReviewContent.Same(WordReviewContent.RowProperties(oldRow), WordReviewContent.RowProperties(newRow)))
                    changes.Add(new(WordReviewPart.TableFormat, DocumentChangeKind.Modified, before.Table(previous, $"第 {pair.Before + 1} 行"),
                        after.Table(current, $"第 {pair.After + 1} 行")));
                foreach (var cell in WordReviewAlignment.Cells(oldRow.Cells, newRow.Cells, token))
                {
                    var oldCell = oldRow.Cells[cell.Before];
                    var newCell = newRow.Cells[cell.After];
                    if (!WordReviewContent.Same(WordReviewContent.CellProperties(oldCell), WordReviewContent.CellProperties(newCell)) &&
                        !oldCell.Paragraphs.IsEmpty && !newCell.Paragraphs.IsEmpty)
                        changes.Add(new(WordReviewPart.TableFormat, DocumentChangeKind.Modified, before.Paragraph(oldCell.Paragraphs[0]),
                            after.Paragraph(newCell.Paragraphs[0])));
                    CompareParagraphs(oldCell.Paragraphs, newCell.Paragraphs,
                        WordReviewAlignment.Paragraphs(oldCell.Paragraphs, newCell.Paragraphs, token));
                }
            }
        }

        void CompareList<T>(ImmutableArray<T> a, ImmutableArray<T> b, WordReviewAlignment.Match[] matches, WordReviewPart part,
            Func<T, WordReviewFragment> oldFragment, Func<T, WordReviewFragment> newFragment, Action<T, T> compare)
        {
            var left = matches.Select(pair => pair.Before).ToHashSet();
            var right = matches.Select(pair => pair.After).ToHashSet();
            for (int index = 0; index < a.Length; index++)
                if (!left.Contains(index)) changes.Add(new(part, DocumentChangeKind.Removed, oldFragment(a[index]), null));
            for (int index = 0; index < b.Length; index++)
                if (!right.Contains(index)) changes.Add(new(part, DocumentChangeKind.Added, null, newFragment(b[index])));
            int last = -1;
            foreach (var pair in matches)
            {
                token.ThrowIfCancellationRequested();
                if (pair.After < last)
                    changes.Add(new(part, DocumentChangeKind.Moved, oldFragment(a[pair.Before]), newFragment(b[pair.After])));
                last = Math.Max(last, pair.After);
                compare(a[pair.Before], b[pair.After]);
            }
        }
    }

    private static bool SameAssets(TextDocument before, TextDocument after) => before.Assets.Count == after.Assets.Count &&
        before.Assets.All(item => after.Assets.TryGetValue(item.Key, out var asset) &&
            item.Value.Bytes.AsSpan().SequenceEqual(asset.Bytes.AsSpan()));
}
