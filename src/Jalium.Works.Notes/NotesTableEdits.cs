using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Notes;

public enum NotesTableAxis { Row, Column }

/// <summary>Inserts before a zero-based position, or removes one row/column with a checkpoint if it contains data.</summary>
public sealed record ChangeNotesTable(Guid ObjectId, NotesTableAxis Axis, int Index, bool Remove = false) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var item = NotesEdits.Object(snapshot, ObjectId);
        NotesSdk.RequirePage(snapshot, item.PageId);
        if (!Enum.IsDefined(Axis)) throw new ArgumentOutOfRangeException(nameof(Axis));
        var rows = RequireTable(item).Rows;
        int width = rows[0].Length;
        bool row = Axis == NotesTableAxis.Row;
        int count = row ? rows.Length : width;
        if (Index < 0 || Index > count || Remove && Index == count) throw new ArgumentOutOfRangeException(nameof(Index));
        if (Remove && count == 1) throw new InvalidOperationException("至少需要保留一行和一列。");
        if (!Remove && count >= (row ? 64 : 16)) throw new InvalidOperationException("笔记表格最多 64 行、16 列。");
        if (Remove && (row ? rows[Index].Any(value => value.Length != 0) : rows.Any(values => values[Index].Length != 0)))
            snapshot = new SaveNotesPageVersion(item.PageId, row ? "删行前自动备份" : "删列前自动备份").Apply(snapshot);
        if (row)
            rows = Remove ? rows.RemoveAt(Index) : rows.Insert(Index, [.. Enumerable.Repeat("", width)]);
        else
            rows = [.. rows.Select(cells => Remove ? cells.RemoveAt(Index) : cells.Insert(Index, ""))];
        return Resize(item, new NotesTable(rows)).Apply(snapshot);
    }

    internal static NotesTable RequireTable(NotesObject item)
    {
        if (item.Content is not NotesTable table) throw new ArgumentException("请选择表格。");
        // An earlier edit in the same transaction can supply a table before final snapshot validation.
        var rows = table.Rows;
        if (rows.IsDefaultOrEmpty || rows.Length > 64 || rows[0].IsDefaultOrEmpty || rows[0].Length > 16 ||
            rows.Any(row => row.IsDefault || row.Length != rows[0].Length || row.Any(value => value is null || value.Length > 8192)))
            throw new InvalidDataException("笔记表格的行、列或单元格无效。");
        return table;
    }

    internal static NotesEdit Resize(NotesObject item, NotesTable content)
    {
        var bounds = item.Bounds;
        double required = Math.Min(640, 76 + content.Rows.Length * 31);
        if (content.Rows.Length > ((NotesTable)item.Content).Rows.Length && bounds.Height < required)
            bounds = bounds with { Height = Math.Min(required, NotesValidation.CoordinateLimit - bounds.Y) };
        return new SetNotesObject(item with { Content = content, Bounds = bounds });
    }
}

/// <summary>Pastes spreadsheet TSV, including quoted tabs and multi-line values, in one revision.</summary>
public sealed record PasteNotesTable(Guid ObjectId, int Row, int Column, string Text) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var item = NotesEdits.Object(snapshot, ObjectId);
        NotesSdk.RequirePage(snapshot, item.PageId);
        var table = ChangeNotesTable.RequireTable(item);
        if (Row < 0 || Row >= table.Rows.Length || Column < 0 || Column >= table.Rows[0].Length)
            throw new ArgumentException("请选择表格内的单元格。");
        if (Text is null || Text.Length > NotesValidation.MaximumTotalText) throw new InvalidDataException("粘贴的文字过长。");
        var rows = table.Rows.Select(row => row.ToList()).ToList();
        int columns = rows[0].Count;
        bool changed = false, backup = false;
        foreach (var (r, c, value) in DelimitedText.Read(Text, '\t'))
        {
            int y = Row + r, x = Column + c;
            if (y >= 64 || x >= 16 || value.Length > 8192)
                throw new InvalidDataException("粘贴超出 64 行、16 列或单格 8192 字符的限制。");
            while (rows.Count <= y) { rows.Add([]); changed = true; }
            columns = Math.Max(columns, x + 1);
            while (rows[y].Count <= x) { rows[y].Add(""); changed = true; }
            if (rows[y][x] == value) continue;
            backup |= rows[y][x].Length != 0;
            rows[y][x] = value;
            changed = true;
        }
        if (!changed) return snapshot;
        if (backup) snapshot = new SaveNotesPageVersion(item.PageId, "覆盖表格前自动备份").Apply(snapshot);
        var result = rows.Select(row => row.Concat(Enumerable.Repeat("", columns - row.Count)).ToImmutableArray());
        return ChangeNotesTable.Resize(item, new NotesTable([.. result])).Apply(snapshot);
    }
}
