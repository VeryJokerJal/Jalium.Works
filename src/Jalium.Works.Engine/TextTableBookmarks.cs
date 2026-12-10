namespace Jalium.Works.Engine;

/// <summary>Describes a logical column insertion or deletion in a replacement table.</summary>
public sealed record TextTableColumnChange(Guid TableId, int Index, bool Insert);

public static partial class TextNavigation
{
    /// <summary>Creates a bookmark for an inclusive rectangle in a Word table's logical grid.</summary>
    public static TextBookmarkRange CreateTableColumnBookmark(TextDocument document, Guid bookmarkId, string name,
        Guid tableId, CellRange selection)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (bookmarkId == Guid.Empty || !IsBookmarkName(name))
            throw new ArgumentException("书签名称或标识无效。", nameof(name));
        var table = document.Tables.FirstOrDefault(item => item.Id == tableId);
        if (table is null || selection.Top < 0 || selection.Left < 0 ||
            selection.Bottom >= table.Rows.Length || selection.Right >= table.ColumnWidths.Length)
            throw new ArgumentOutOfRangeException(nameof(selection), "请选择表格中的书签范围。");

        var scope = new TextBookmarkTableColumns(tableId, table.Rows[selection.Top].Id, table.Rows[selection.Bottom].Id,
            selection.Left, selection.Right);
        var bookmark = new TextBookmarkRange(bookmarkId, name, new(Guid.Empty, 0), new(Guid.Empty, 0)) { TableColumns = scope };
        return NormalizeTableBookmark(document, bookmark) ?? throw new InvalidDataException("表格书签范围中没有可定位的单元格。");
    }

    /// <summary>Gets a column bookmark's current inclusive rectangle in the logical grid.</summary>
    public static bool TryGetTableBookmarkRange(TextDocument document, TextBookmarkRange bookmark, out CellRange range)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(bookmark);
        return TryGetTableBookmarkRange(document, bookmark.TableColumns, out _, out range);
    }

    internal static TextBookmarkRange? NormalizeTableBookmark(TextDocument document, TextBookmarkRange bookmark)
    {
        if (bookmark.TableColumns is null) return bookmark;
        TextParagraph? first = null, last = null;
        foreach (var paragraph in TableBookmarkParagraphs(document, bookmark))
        {
            first ??= paragraph;
            last = paragraph;
        }
        return first is null || last is null ? null : bookmark with
        {
            Start = new(first.Id, 0), End = new(last.Id, last.Text.Length)
        };
    }

    internal static IEnumerable<TextParagraph> TableBookmarkParagraphs(TextDocument document, TextBookmarkRange bookmark)
    {
        if (!TryGetTableBookmarkRange(document, bookmark.TableColumns, out var table, out var range)) yield break;
        var grid = new TextTableGrid(table);
        var owners = new Dictionary<Guid, TextTableSlot>();
        for (int row = range.Top; row <= range.Bottom; row++)
            foreach (var slot in grid.Row(row))
                if (slot.Range.Intersects(range))
                {
                    var owner = slot.IsOwner ? slot : grid.Resolve(slot.Range.Start);
                    owners.TryAdd(owner.Cell.Id, owner);
                }
        var hierarchy = new TextTableHierarchy(document.Tables);
        foreach (var owner in owners.Values.OrderBy(slot => slot.Range.Top).ThenBy(slot => slot.Range.Left))
            foreach (var paragraph in hierarchy.CellParagraphs(owner.Cell))
                yield return paragraph;
    }

    internal static TextDocument RemapTableBookmarks(TextDocument before, TextDocument after, TextTableColumnChange? change,
        bool navigationSupplied)
    {
        if (before.Tables == after.Tables) return after;
        var prior = ScopedBookmarks(before).ToDictionary(bookmark => bookmark.Id);
        var existing = ScopedBookmarks(after).ToDictionary(bookmark => bookmark.Id);
        var updates = new Dictionary<Guid, TextBookmarkRange?>();
        foreach (var id in prior.Keys.Union(existing.Keys))
        {
            var current = existing.GetValueOrDefault(id);
            var original = prior.GetValueOrDefault(id);
            if (navigationSupplied && current is null) continue;
            var next = original is null || navigationSupplied && current != original
                ? NormalizeTableBookmark(after, current!)
                : ProjectBookmark(before, after, original, change);
            if (next != current) updates.Add(id, next);
        }
        return UpdateBookmarks(after, updates);

        static IEnumerable<TextBookmarkRange> ScopedBookmarks(TextDocument document) =>
            document.Tables.SelectMany(table => table.Rows).SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs)
                .SelectMany(paragraph => paragraph.Bookmarks.Where(mark => mark.TableColumns is not null).Select(mark => Range(paragraph, mark)));
    }

    private static TextBookmarkRange? ProjectBookmark(TextDocument before, TextDocument after, TextBookmarkRange bookmark,
        TextTableColumnChange? change)
    {
        if (!TryGetTableBookmarkRange(before, bookmark.TableColumns, out var source, out var prior) ||
            after.Tables.FirstOrDefault(table => table.Id == source.Id) is not { } target)
            return null;
        var selectedRows = source.Rows.Skip(prior.Top).Take(prior.Bottom - prior.Top + 1).Select(row => row.Id).ToHashSet();
        int firstRow = -1, lastRow = -1;
        for (int index = 0; index < target.Rows.Length; index++)
        {
            if (!selectedRows.Contains(target.Rows[index].Id)) continue;
            if (firstRow < 0) firstRow = index;
            lastRow = index;
        }
        if (firstRow < 0) return null;

        int firstColumn = prior.Left, lastColumn = prior.Right;
        if (change?.TableId == source.Id)
        {
            int index = change.Index;
            if (index < 0 || index >= source.ColumnWidths.Length + (change.Insert ? 1 : 0) ||
                target.ColumnWidths.Length != source.ColumnWidths.Length + (change.Insert ? 1 : -1))
                throw new InvalidDataException("表格列变更与书签位置不一致。");
            if (change.Insert)
            {
                if (index <= firstColumn) firstColumn++;
                if (index <= lastColumn) lastColumn++;
            }
            else
            {
                if (index < firstColumn) firstColumn--;
                if (index <= lastColumn) lastColumn--;
            }
        }

        lastColumn = Math.Min(lastColumn, target.ColumnWidths.Length - 1);
        if (firstColumn > lastColumn) return null;
        return NormalizeTableBookmark(after, bookmark with
        {
            TableColumns = new(target.Id, target.Rows[firstRow].Id, target.Rows[lastRow].Id, firstColumn, lastColumn)
        });
    }

    private static bool TryGetTableBookmarkRange(TextDocument document, TextBookmarkTableColumns? scope,
        out TextTable table, out CellRange range)
    {
        table = null!;
        range = default;
        if (scope is null || scope.FirstColumn < 0 || scope.LastColumn < scope.FirstColumn ||
            document.Tables.FirstOrDefault(item => item.Id == scope.TableId) is not { } found ||
            scope.LastColumn >= found.ColumnWidths.Length)
            return false;
        int first = DocumentValidation.FindIndex(found.Rows, row => row.Id == scope.FirstRowId);
        int last = DocumentValidation.FindIndex(found.Rows, row => row.Id == scope.LastRowId);
        if (first < 0 || last < first) return false;
        table = found;
        range = new(new(first, scope.FirstColumn), new(last, scope.LastColumn));
        return true;
    }
}
