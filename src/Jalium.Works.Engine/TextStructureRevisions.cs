using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

[JsonDerivedType(typeof(TextSectionBreakRevision), "sectionBreak")]
[JsonDerivedType(typeof(TextSectionFormatRevision), "sectionFormat")]
[JsonDerivedType(typeof(TextParagraphFormatRevision), "paragraphFormat")]
[JsonDerivedType(typeof(TextParagraphBoundaryRevision), "paragraphBoundary")]
[JsonDerivedType(typeof(TextTableRowRevision), "tableRow")]
public abstract record TextStructureRevision(Guid Id, string Author, DateTimeOffset? At);

/// <summary>Previous paragraph properties. Text and inline anchors stay in the live paragraph.</summary>
public sealed record TextParagraphFormatRevision(Guid Id, string Author, DateTimeOffset? At, TextParagraph Previous)
    : TextStructureRevision(Id, Author, At)
{
    [JsonIgnore]
    public Guid ParagraphId => Previous.Id;
}

/// <summary>A row insertion, or a removed row kept at its position in the marked-up grid.</summary>
public sealed record TextTableRowRevision(Guid Id, string Author, DateTimeOffset? At, Guid TableId, Guid RowId,
    TextTableRow? Removed = null, int? RemovedIndex = null) : TextStructureRevision(Id, Author, At);

internal static class TextStructureRevisions
{
    internal static TextParagraph Properties(TextParagraph paragraph) => paragraph with
    {
        Runs = [], Links = [], Fields = [], Bookmarks = [], PhoneticGuides = [], NativeParagraphId = null
    };

    internal static TextParagraph RestoreProperties(TextParagraph paragraph, TextParagraph previous) => previous with
    {
        Runs = paragraph.Runs, Links = paragraph.Links, Fields = paragraph.Fields,
        Bookmarks = paragraph.Bookmarks, PhoneticGuides = paragraph.PhoneticGuides, NativeParagraphId = paragraph.NativeParagraphId
    };

    internal static bool SameProperties(TextParagraph first, TextParagraph second)
    {
        var left = Properties(first);
        var right = Properties(second);
        if (left == right) return true;
        return left.Layout is { } a && right.Layout is { } b && a.Tabs.SequenceEqual(b.Tabs) &&
            left with { Layout = a with { Tabs = b.Tabs } } == right;
    }

    internal static TextDocument TrackFormat(TextDocument before, TextDocument after, TextParagraph old,
        string? author, DateTimeOffset? at)
    {
        if (!before.TrackTextRevisions || author is null) return after;
        if (!TextRevisions.IsAuthor(author)) throw new InvalidDataException("请输入有效的修订作者。");
        var prior = before.StructureRevisions.OfType<TextParagraphFormatRevision>().FirstOrDefault(item => item.ParagraphId == old.Id);
        if (prior is not null && prior.Author != author) throw ReviewFirst();
        var current = TextComments.Paragraphs(after).First(paragraph => paragraph.Id == old.Id);
        if (prior is not null)
        {
            var edited = SameProperties(current, prior.Previous)
                ? after.StructureRevisions.Remove(prior)
                : after.StructureRevisions.Replace(prior, prior with { At = at });
            return after with { StructureRevisions = edited };
        }
        CheckCapacity(after.StructureRevisions.Length);
        return after with { StructureRevisions = after.StructureRevisions.Add(new TextParagraphFormatRevision(
            Guid.NewGuid(), author, at, Properties(old))) };
    }

    internal static TextDocument TrackRows(TextDocument before, TextDocument after, string author, DateTimeOffset? at)
    {
        const string message = "追踪时可以插入或删除独立的表格行。请先处理合并单元格、关联对象或现有修订。";
        if (!TextRevisions.IsAuthor(author) || before.Tables.Length != after.Tables.Length ||
            !before.Paragraphs.Select(item => item.Id).SequenceEqual(after.Paragraphs.Select(item => item.Id)))
            throw new InvalidOperationException(message);
        var changes = before.Tables.Zip(after.Tables).Where(pair => pair.First != pair.Second).Take(2).ToArray();
        if (changes.Length != 1) throw new InvalidOperationException(message);
        var (old, updated) = changes[0];
        if (!old.VerticalMerges.IsEmpty || !updated.VerticalMerges.IsEmpty ||
            old with { Rows = updated.Rows, VerticalMerges = updated.VerticalMerges } != updated ||
            Math.Abs(old.Rows.Length - updated.Rows.Length) != 1)
            throw new InvalidOperationException(message);
        bool insert = updated.Rows.Length > old.Rows.Length;
        var longer = insert ? updated.Rows : old.Rows;
        var shorter = insert ? old.Rows : updated.Rows;
        int atVisible = 0;
        while (atVisible < shorter.Length && longer[atVisible].Id == shorter[atVisible].Id) atVisible++;
        var changed = longer[atVisible];
        if (!longer.RemoveAt(atVisible).Select(row => row.Id).SequenceEqual(shorter.Select(row => row.Id)) ||
            !CanRemove(insert ? after : before, old, changed))
            throw new InvalidOperationException(message);
        var existing = before.StructureRevisions.OfType<TextTableRowRevision>().Where(item => item.TableId == old.Id).ToArray();
        if (!insert)
        {
            var deletedParagraphs = changed.Cells.SelectMany(cell => cell.Paragraphs).Select(paragraph => paragraph.Id).ToHashSet();
            if (existing.Any(item => item.RowId == changed.Id) ||
                before.StructureRevisions.Any(item => item switch
                {
                    TextParagraphFormatRevision format => deletedParagraphs.Contains(format.ParagraphId),
                    TextParagraphBoundaryRevision boundary => deletedParagraphs.Contains(boundary.ParagraphId),
                    _ => false
                }))
                throw ReviewFirst();
        }
        CheckCapacity(after.StructureRevisions.Length);
        var physical = PhysicalRows(old, existing).ToList();
        int index = insert && atVisible == old.Rows.Length ? physical.Count :
            physical.FindIndex(item => item.Row.Id == old.Rows[atVisible].Id);
        var added = new TextTableRowRevision(Guid.NewGuid(), author, at, old.Id, changed.Id,
            insert ? null : changed, insert ? null : index);
        if (insert) physical.Insert(index, (changed, added));
        else physical[index] = (changed, added);
        return after with { StructureRevisions = Reindex(after.StructureRevisions, old.Id, physical) };
    }

    internal static bool Independent(TextTableRow row) => !row.Cells.IsDefaultOrEmpty && row.Cells.All(cell =>
        cell is { Paragraphs.IsDefaultOrEmpty: false } && cell.Paragraphs.All(paragraph =>
            paragraph is { Fields.IsEmpty: true, Links.IsEmpty: true, Bookmarks.IsEmpty: true, Runs.IsDefault: false } &&
            paragraph.Runs.All(run => run is { Picture: null, Equation: null, ContentControl: null })));

    internal static bool CanRemove(TextDocument document, TextTable table, TextTableRow row)
    {
        if (!Independent(row) || !table.VerticalMerges.IsEmpty) return false;
        var cells = row.Cells.Select(cell => cell.Id).ToHashSet();
        var ids = row.Cells.SelectMany(cell => cell.Paragraphs).Select(paragraph => paragraph.Id).ToHashSet();
        return !document.Tables.Any(item => item.ParentCellId is { } parent && cells.Contains(parent)) &&
            !document.CommentThreads.Any(item => ids.Contains(item.Anchor.ParagraphId) ||
                item.Anchor.End is { } end && ids.Contains(end.ParagraphId)) &&
            !document.Notes.Any(item => ids.Contains(item.ParagraphId)) &&
            !document.FieldSpans.Any(item => ids.Contains(item.Start.ParagraphId) || ids.Contains(item.End.ParagraphId)) &&
            !document.EditableRanges.Any(item => ids.Contains(item.Start.ParagraphId) || ids.Contains(item.End.ParagraphId)) &&
            !document.Revisions.Any(item => item.MoveId.HasValue && ids.Contains(item.ParagraphId));
    }

    internal static IEnumerable<(TextTableRow Row, TextTableRowRevision? Mark)> PhysicalRows(TextTable table,
        IEnumerable<TextTableRowRevision> revisions)
    {
        var marks = revisions.ToDictionary(item => item.RowId);
        var removed = marks.Values.Where(item => item.Removed is not null).OrderBy(item => item.RemovedIndex).ToArray();
        int visible = 0, archived = 0;
        for (int index = 0; index < table.Rows.Length + removed.Length; index++)
        {
            if (archived < removed.Length && removed[archived].RemovedIndex == index)
            {
                var mark = removed[archived++];
                yield return (mark.Removed!, mark);
            }
            else
            {
                var row = table.Rows[visible++];
                yield return (row, marks.GetValueOrDefault(row.Id));
            }
        }
    }

    internal static TextDocument Review(TextDocument document, HashSet<Guid> requested, bool accept)
    {
        var selected = document.StructureRevisions.Where(item => requested.Contains(item.Id)).ToArray();
        if (selected.Length == 0) return document;
        var remaining = document.StructureRevisions.Where(item => !requested.Contains(item.Id)).ToImmutableArray();
        var paragraphs = accept ? null : selected.OfType<TextParagraphFormatRevision>().ToDictionary(item => item.ParagraphId, item => item.Previous);
        var tables = document.Tables;
        var removed = new HashSet<Guid>();
        var byTable = document.StructureRevisions.OfType<TextTableRowRevision>().ToLookup(item => item.TableId);
        foreach (var group in selected.OfType<TextTableRowRevision>().GroupBy(item => item.TableId))
        {
            int tableIndex = DocumentValidation.IndexOf(tables, table => table.Id == group.Key);
            var table = tables[tableIndex];
            var revised = new List<(TextTableRow Row, TextTableRowRevision? Mark)>();
            foreach (var entry in PhysicalRows(table, byTable[group.Key]))
            {
                if (entry.Mark is not { } mark || !requested.Contains(mark.Id))
                    revised.Add(entry);
                else if (accept == (mark.Removed is null))
                    revised.Add((entry.Row, null));
                else if (mark.Removed is null)
                {
                    if (!CanRemove(document, table, entry.Row)) throw ReviewFirst();
                    foreach (var paragraph in entry.Row.Cells.SelectMany(cell => cell.Paragraphs))
                        removed.Add(paragraph.Id);
                }
            }
            var visible = revised.Where(entry => entry.Mark?.Removed is null).Select(entry => entry.Row).ToImmutableArray();
            if (visible.IsEmpty) throw new InvalidOperationException("此表格至少需要保留一行。请一起审阅被删除的行。");
            if (!table.Rows.SequenceEqual(visible)) tables = tables.SetItem(tableIndex, table with { Rows = visible });
            remaining = Reindex(remaining, table.Id, revised);
        }
        var result = document with
        {
            Tables = tables,
            StructureRevisions = [.. remaining.Where(item => item is not TextParagraphFormatRevision format || !removed.Contains(format.ParagraphId))],
            Revisions = removed.Count == 0 ? document.Revisions : [.. document.Revisions.Where(item => !removed.Contains(item.ParagraphId))]
        };
        if (paragraphs is { Count: > 0 }) result = RestoreFormatting(result, paragraphs);
        return accept ? result : TextSectionFormatRevisions.Restore(result, selected.OfType<TextSectionFormatRevision>());
    }

    private static ImmutableArray<TextStructureRevision> Reindex(ImmutableArray<TextStructureRevision> other, Guid table,
        List<(TextTableRow Row, TextTableRowRevision? Mark)> physical) =>
        [.. other.Where(item => item is not TextTableRowRevision row || row.TableId != table),
            .. physical.Select((item, index) => item.Mark is { Removed: not null } mark ? mark with { RemovedIndex = index } : item.Mark)
                .OfType<TextTableRowRevision>()];

    private static TextDocument RestoreFormatting(TextDocument document, Dictionary<Guid, TextParagraph> properties)
    {
        TextParagraph Map(TextParagraph paragraph) => properties.TryGetValue(paragraph.Id, out var prior) ? RestoreProperties(paragraph, prior) : paragraph;
        return document with
        {
            Paragraphs = [.. document.Paragraphs.Select(Map)],
            Tables = [.. document.Tables.Select(table => table with
            {
                Rows = [.. table.Rows.Select(row => row with
                {
                    Cells = [.. row.Cells.Select(cell => cell with { Paragraphs = [.. cell.Paragraphs.Select(Map)] })]
                })]
            })]
        };
    }

    internal static void Validate(TextDocument document)
    {
        var revisions = document.StructureRevisions;
        if (revisions.Length > TextRevisions.Maximum) throw Invalid();
        var physical = TextParagraphBoundaries.ValidatedPhysicalDocument(document);
        if (revisions.IsEmpty) return;
        var ids = document.Revisions.Select(item => item.Id).ToHashSet();
        var paragraphs = TextComments.Paragraphs(physical).ToDictionary(paragraph => paragraph.Id);
        var formatting = new Dictionary<Guid, TextParagraph>();
        foreach (var item in revisions)
        {
            if (item is null || item.Id == Guid.Empty || !ids.Add(item.Id) || !TextRevisions.IsAuthor(item.Author)) throw Invalid();
            if (item is TextParagraphFormatRevision format)
            {
                if (format.Previous is null || format.Previous != Properties(format.Previous) ||
                    !paragraphs.ContainsKey(format.ParagraphId) || !formatting.TryAdd(format.ParagraphId, format.Previous))
                    throw Invalid();
            }
            else if (item is not (TextTableRowRevision or TextBoundaryRevision or TextSectionFormatRevision)) throw Invalid();
        }
        TextSectionFormatRevisions.Validate(physical);
        if (!ReferenceEquals(document, physical)) TextRevisions.Validate(physical);
        var restored = formatting.Count == 0 ? physical : RestoreFormatting(physical, formatting);
        var tables = restored.Tables.ToBuilder();
        var tableIndices = restored.Tables.Select((table, index) => (table.Id, index)).ToDictionary(item => item.Id, item => item.index);
        foreach (var group in revisions.OfType<TextTableRowRevision>().GroupBy(item => item.TableId))
        {
            if (!tableIndices.TryGetValue(group.Key, out int at)) throw Invalid();
            var table = tables[at];
            int size = table.Rows.Length + group.Count(item => item.Removed is not null);
            if (!table.VerticalMerges.IsEmpty || size > 12_000) throw Invalid();
            var visible = table.Rows.Select(row => row.Id).ToHashSet();
            var indexes = new HashSet<int>();
            var rowIds = new HashSet<Guid>();
            foreach (var item in group)
            {
                if (!rowIds.Add(item.RowId)) throw Invalid();
                if (item.Removed is { } removed)
                {
                    if (removed.Id != item.RowId || visible.Contains(removed.Id) || item.RemovedIndex is not { } index ||
                        index < 0 || index >= size || !indexes.Add(index) || removed.Cells.IsDefaultOrEmpty || !Independent(removed))
                        throw Invalid();
                }
                else if (!visible.Contains(item.RowId) || item.RemovedIndex is not null) throw Invalid();
            }
            if (indexes.Count != 0) tables[at] = table with { Rows = [.. PhysicalRows(table, group).Select(item => item.Row)] };
        }
        restored = restored with { Tables = tables.ToImmutable() };
        DocumentValidation.TextBody(restored.Paragraphs, restored.Tables, restored.Assets, restored.PagePictures, restored.FieldSpans);
        TextStyleResolver.ValidateAssignments(restored.Styles, restored.Paragraphs, restored.Tables);
        TextNumbering.Validate(restored);
    }

    internal static void CheckEdit(TextDocument before, TextDocument after)
    {
        if (before.StructureRevisions.IsEmpty && after.StructureRevisions.IsEmpty) return;
        if (before.StructureRevisions == after.StructureRevisions)
        {
            TextSectionFormatRevisions.CheckEdit(before, after);
            if (before.Paragraphs == after.Paragraphs && before.Tables == after.Tables && before.Styles == after.Styles &&
                before.Lists == after.Lists && before.ListStyles == after.ListStyles && before.Revisions == after.Revisions &&
                before.CommentThreads == after.CommentThreads && before.FieldSpans == after.FieldSpans) return;
            var paragraphIds = before.StructureRevisions.OfType<TextParagraphFormatRevision>().Select(item => item.ParagraphId).ToHashSet();
            var old = TextComments.Paragraphs(before).Where(item => paragraphIds.Contains(item.Id)).ToDictionary(item => item.Id);
            var updated = TextComments.Paragraphs(after).Where(item => paragraphIds.Contains(item.Id)).ToArray();
            if (updated.Length != old.Count || updated.Any(item => !SameProperties(old[item.Id], item)))
                throw ReviewFirst();
            var tableIds = before.StructureRevisions.OfType<TextTableRowRevision>().Select(item => item.TableId).ToHashSet();
            var oldTables = before.Tables.Where(table => tableIds.Contains(table.Id)).ToDictionary(table => table.Id);
            var newTables = after.Tables.Where(table => tableIds.Contains(table.Id)).ToArray();
            if (newTables.Length != oldTables.Count || newTables.Any(table => !SameGrid(oldTables[table.Id], table)))
                throw ReviewFirst();
        }
        Validate(after);

        static bool SameGrid(TextTable previous, TextTable current) => current.VerticalMerges.IsEmpty &&
            previous.ColumnWidths.Length == current.ColumnWidths.Length &&
            previous.Rows.Select(row => row.Id).SequenceEqual(current.Rows.Select(row => row.Id));
    }

    internal static TextParagraph? Anchor(TextDocument document, TextStructureRevision revision)
    {
        if (revision is TextParagraphFormatRevision format)
            return TextComments.Paragraphs(document).FirstOrDefault(item => item.Id == format.ParagraphId);
        if (revision is not TextTableRowRevision row || document.Tables.FirstOrDefault(item => item.Id == row.TableId) is not { } table)
            return null;
        if (row.Removed is null)
            return table.Rows.FirstOrDefault(item => item.Id == row.RowId)?.Cells[0].Paragraphs[0];
        int position = row.RemovedIndex!.Value - document.StructureRevisions.OfType<TextTableRowRevision>()
            .Count(other => other.TableId == row.TableId && other.RemovedIndex < row.RemovedIndex);
        return table.Rows[Math.Clamp(position, 0, table.Rows.Length - 1)].Cells[0].Paragraphs[0];
    }

    private static void CheckCapacity(int count)
    {
        if (count >= TextRevisions.Maximum) throw new InvalidOperationException("结构修订已达到容量限制。");
    }

    private static InvalidDataException Invalid() => new("段落或表格结构修订的数据无效。");
    private static InvalidOperationException ReviewFirst() => new("请先审阅相关段落或表格行上的修订。");
}
