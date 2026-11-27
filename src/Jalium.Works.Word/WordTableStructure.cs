using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    public static TextTable GetTable(WorksSession session, Guid tableId, long? revision = null) =>
        FindTable(GetDocument(session, revision), tableId);

    /// <summary>Merges the rectangle and retains populated cells as paragraphs in row order.</summary>
    public static EditResult MergeTableCells(WorksSession session, Guid tableId, CellRange range, long? revision = null) =>
        EditTable(session, tableId, revision, (document, table) => WordTableStructure.Merge(document, table, range));

    /// <summary>Restores the rectangular grid and leaves the merged content in its upper-left cell.</summary>
    public static EditResult SplitTableCell(WorksSession session, Guid tableId, CellAddress address, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStructure.Split(table, address));

    public static EditResult InsertTableRow(WorksSession session, Guid tableId, int index, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStructure.ChangeAxis(table, index, rows: true, insert: true));

    public static EditResult DeleteTableRow(WorksSession session, Guid tableId, int index, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStructure.ChangeAxis(table, index, rows: true, insert: false));

    public static EditResult InsertTableColumn(WorksSession session, Guid tableId, int index, double width = 90, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStructure.ChangeAxis(table, index, rows: false, insert: true, width));

    public static EditResult DeleteTableColumn(WorksSession session, Guid tableId, int index, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStructure.ChangeAxis(table, index, rows: false, insert: false));

    public static EditResult SetTableColumnWidth(WorksSession session, Guid tableId, int column, double points, long? revision = null) =>
        EditTable(session, tableId, revision, (document, table) => WordTableStructure.SetColumnWidth(table, column, points,
            () => DocumentOutput.MeasureWordTableColumns(document, table)));

    /// <summary>Changes fixed or automatic sizing. With automatic sizing, a percentage of 100 fills the available text column.</summary>
    public static EditResult SetTableLayout(WorksSession session, Guid tableId, TextTableLayout layout,
        TextTablePreferredWidth? preferredWidth = null, long? revision = null) =>
        EditTable(session, tableId, revision, (document, table) => WordTableStructure.SetLayout(table, layout, preferredWidth,
            () => DocumentOutput.MeasureWordTableColumns(document, table)));

    /// <summary>Resolves the displayed column widths at the specified revision using the fixed-page layout.</summary>
    public static Task<ImmutableArray<double>> GetTableColumnWidthsAsync(WorksSession session, Guid tableId,
        double? availableWidth = null, long? revision = null, FixedPageSettings? settings = null, CancellationToken cancellationToken = default)
    {
        var document = GetDocument(session, revision);
        var table = FindTable(document, tableId);
        return Task.Run(() => DocumentOutput.MeasureWordTableColumns(document, table, availableWidth, settings, cancellationToken), cancellationToken);
    }

    public static EditResult SetTableCellText(WorksSession session, Guid tableId, CellAddress address, string text, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStructure.EditText(table, address, text));

    private static TextTable FindTable(TextDocument document, Guid id) =>
        document.Tables.FirstOrDefault(table => table.Id == id) ??
        throw new ArgumentException("找不到指定的正文表格。", nameof(id));

    private static EditResult EditTable(WorksSession session, Guid tableId, long? revision, Func<TextDocument, TextTable, TextTable> change)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("表格编辑需要正文会话。", nameof(session));
        var original = FindTable(document, tableId);
        var replacement = change(document, original);
        return session.ApplyCommands(new(document.Id, snapshot.Revision, Guid.NewGuid(), "word.table",
            [new ReplaceParagraphs(document.Paragraphs, document.Tables.Replace(original, replacement),
                RevisionAuthor: "Works SDK", RevisionTime: DateTimeOffset.UtcNow)]));
    }
}

internal static class WordTableStructure
{
    internal static TextTable Merge(TextDocument document, TextTable table, CellRange selection)
    {
        if (selection.Top < 0 || selection.Left < 0 || selection.Bottom >= table.Rows.Length ||
            selection.Right >= table.ColumnWidths.Length)
            throw new ArgumentOutOfRangeException(nameof(selection), "请选择表格内的合并范围。");
        var grid = new TextTableGrid(table);
        var all = grid.Owners().ToArray();
        var selected = all.Where(slot => selection.Intersects(slot.Range)).ToArray();
        if (selected.Any(slot => !selection.Contains(slot.Range.Start) || !selection.Contains(slot.Range.End)))
            throw new InvalidOperationException("请选择完整的已合并单元格再合并。");
        if (selected.Length == 1) return table;

        var anchored = document.Notes.Select(note => note.ParagraphId)
            .Concat(document.CommentThreads.Select(thread => thread.Anchor.ParagraphId))
            .Concat(document.Revisions.Select(revision => revision.ParagraphId))
            .Concat(document.EditableRanges.SelectMany(range => new[] { range.Start.ParagraphId, range.End.ParagraphId }))
            .ToHashSet();
        var owner = selected[0];
        var top = owner.Cell with
        {
            Paragraphs = owner.Cell.Paragraphs.AddRange(selected.Skip(1).Select(slot => slot.Cell)
                .Where(cell => TextTableGrid.HasContent(cell) || cell.Paragraphs.Any(paragraph => anchored.Contains(paragraph.Id)))
                .SelectMany(cell => cell.Paragraphs))
        };
        var normalized = new CellRange(new(selection.Top, selection.Left), new(selection.Bottom, selection.Right));
        return Rebuild(table, grid, table.Rows, table.ColumnWidths,
            all.Where(slot => !selection.Intersects(slot.Range)).Append(owner with { Cell = top, Range = normalized }));
    }

    internal static TextTable Split(TextTable table, CellAddress address)
    {
        var grid = new TextTableGrid(table);
        var owner = grid.Resolve(address);
        if (owner.Range.Count == 1) return table;
        var top = new CellAddress(owner.Range.Top, owner.Range.Left);
        return Rebuild(table, grid, table.Rows, table.ColumnWidths,
            grid.Owners().Select(slot => slot.Cell.Id == owner.Cell.Id ? slot with { Range = new(top, top) } : slot));
    }

    internal static TextTable ChangeAxis(TextTable table, int index, bool rows, bool insert, double width = 90)
    {
        int count = rows ? table.Rows.Length : table.ColumnWidths.Length;
        if (index < 0 || index >= count + (insert ? 1 : 0))
            throw new ArgumentOutOfRangeException(nameof(index), "请选择表格内的行或列。");
        if (insert && count == (rows ? 12_000 : 63))
            throw new InvalidOperationException("表格已达到行列容量。");
        if (!insert && count == 1)
            throw new InvalidOperationException("表格至少需要一行和一列。");
        var structureRows = table.Rows;
        var widths = table.ColumnWidths;
        if (rows)
            structureRows = insert
                ? structureRows.Insert(index, new(Guid.NewGuid(), [], Header: index < table.RepeatingHeaderRowCount))
                : structureRows.RemoveAt(index);
        else
            widths = insert ? widths.Insert(index, CheckedWidth(width)) : widths.RemoveAt(index);

        var grid = new TextTableGrid(table);
        var placements = new List<TextTableSlot>();
        foreach (var slot in grid.Owners())
            if (Adjusted(slot.Range, index, rows, insert) is { } range) placements.Add(slot with { Range = range });
        return Rebuild(table, grid, structureRows, widths, placements);
    }

    internal static TextTable SetColumnWidth(TextTable table, int column, double points, Func<ImmutableArray<double>> currentWidths)
    {
        if (column < 0 || column >= table.ColumnWidths.Length)
            throw new ArgumentOutOfRangeException(nameof(column), "请选择表格内的一列。");
        points = CheckedWidth(points);
        table = SetLayout(table, TextTableLayout.Fixed, null, currentWidths);
        if (table.ColumnWidths[column] == points) return table;
        return table with { ColumnWidths = table.ColumnWidths.SetItem(column, points) };
    }

    internal static bool UsesFittedColumns(TextTable table) => table.Layout == TextTableLayout.AutoFit ||
        table.PreferredWidth is not null || table.Rows[0].Cells.Any(cell => cell.PreferredWidth is not null);

    internal static TextTable SetLayout(TextTable table, TextTableLayout layout, TextTablePreferredWidth? preferredWidth,
        Func<ImmutableArray<double>> currentWidths)
    {
        if (!Enum.IsDefined(layout)) throw new ArgumentOutOfRangeException(nameof(layout));
        if (preferredWidth is { IsValid: false }) throw new ArgumentOutOfRangeException(nameof(preferredWidth));
        var widths = layout == TextTableLayout.Fixed && preferredWidth is null && UsesFittedColumns(table)
            ? currentWidths().Select(value => Math.Clamp(value, 1, 14_400)).ToImmutableArray() : table.ColumnWidths;
        var rows = table.Rows.ToBuilder();
        bool changedCells = false;
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (!row.Cells.Any(cell => cell.PreferredWidth is not null)) continue;
            rows[index] = row with { Cells = row.Cells.Select(cell => cell.PreferredWidth is null ? cell : cell with { PreferredWidth = null }).ToImmutableArray() };
            changedCells = true;
        }
        return table.Layout == layout && table.PreferredWidth == preferredWidth && widths == table.ColumnWidths && !changedCells
            ? table : table with { Layout = layout, PreferredWidth = preferredWidth, ColumnWidths = widths, Rows = changedCells ? rows.MoveToImmutable() : table.Rows };
    }

    internal static TextTable EditText(TextTable table, CellAddress address, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var slot = new TextTableGrid(table).Resolve(address);
        var cell = slot.Cell;
        if (text == CellText(cell)) return table;
        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length < cell.Paragraphs.Length && cell.Paragraphs.Skip(lines.Length).Any(ContainsInlineObjects))
            throw new InvalidOperationException("请先保留或移除末段的图片、公式或内容控件，再修改表格文字。");
        var paragraphs = lines.Select((line, index) =>
        {
            if (index >= cell.Paragraphs.Length) return TextParagraph.Create(line);
            var old = cell.Paragraphs[index];
            if (old.Text == line) return old;
            if (ContainsInlineObjects(old))
                throw new InvalidOperationException("含图片、公式或内容控件的单元格段落需要保留这些对象。");
            return TextNavigation.ReplaceRuns(old, [new TextRun(line, old.Runs.FirstOrDefault()?.Format ?? new())]);
        }).ToImmutableArray();
        var row = table.Rows[slot.Row];
        return table with { Rows = table.Rows.SetItem(slot.Row, row with
        {
            Cells = row.Cells.SetItem(slot.Index, cell with { Paragraphs = paragraphs })
        }) };

        static bool ContainsInlineObjects(TextParagraph paragraph) =>
            paragraph.Runs.Any(run => run.Picture is not null || run.Equation is not null || run.ContentControl is not null);
    }

    internal static string CellText(TextTableCell cell) =>
        string.Join('\n', cell.Paragraphs.Select(paragraph => paragraph.Text));

    private static double CheckedWidth(double value) => double.IsFinite(value) && value is >= 1 and <= 14_400
        ? value : throw new ArgumentOutOfRangeException(nameof(value), "列宽应为 1 到 14,400 磅。");

    private static CellRange? Adjusted(CellRange range, int at, bool rows, bool insert)
    {
        int start = rows ? range.Top : range.Left, end = rows ? range.Bottom : range.Right;
        if (at > end) return range;
        if (!insert && start == end && start == at) return null;
        int shift = insert ? 1 : -1;
        if (insert ? at <= start : at < start) start += shift;
        end += shift;
        return rows ? new(new(start, range.Left), new(end, range.Right)) :
            new(new(range.Top, start), new(range.Bottom, end));
    }

    private static TextTable Rebuild(TextTable table, TextTableGrid original, ImmutableArray<TextTableRow> rows,
        ImmutableArray<double> widths, IEnumerable<TextTableSlot> owners)
    {
        var continuations = new Dictionary<(Guid Row, Guid Cell), TextTableCell>();
        for (int row = 0; row < table.Rows.Length; row++)
            foreach (var slot in original.Row(row))
                if (!slot.IsOwner)
                {
                    var owner = original.Resolve(new(row, slot.Range.Left));
                    continuations.Add((table.Rows[row].Id, owner.Cell.Id), slot.Cell);
                }
        var cells = Enumerable.Range(0, rows.Length).Select(_ => new SortedDictionary<int, TextTableCell>()).ToArray();
        var merges = ImmutableArray.CreateBuilder<CellRange>();
        foreach (var slot in owners.OrderBy(item => item.Range.Top).ThenBy(item => item.Range.Left))
        {
            var range = slot.Range;
            int span = range.Right - range.Left + 1;
            cells[range.Top].Add(range.Left, WithSpan(slot.Cell, span));
            if (range.Bottom == range.Top) continue;
            merges.Add(range);
            for (int row = range.Top + 1; row <= range.Bottom; row++)
                cells[row].Add(range.Left, WithSpan(continuations.GetValueOrDefault((rows[row].Id, slot.Cell.Id)) ?? TextTableCell.Create(), span));
        }
        var rebuilt = rows.ToBuilder();
        for (int row = 0; row < rows.Length; row++)
        {
            var positioned = ImmutableArray.CreateBuilder<TextTableCell>();
            for (int column = 0; column < widths.Length;)
            {
                var cell = cells[row].GetValueOrDefault(column) ?? TextTableCell.Create();
                positioned.Add(cell);
                column += cell.ColumnSpan;
            }
            rebuilt[row] = rows[row] with { Cells = positioned.ToImmutable() };
        }
        return table with { Rows = rebuilt.MoveToImmutable(), ColumnWidths = widths, VerticalMerges = merges.ToImmutable() };

        static TextTableCell WithSpan(TextTableCell cell, int span) => cell.ColumnSpan == span ? cell :
            cell with { ColumnSpan = span, PreferredWidth = null };
    }
}
