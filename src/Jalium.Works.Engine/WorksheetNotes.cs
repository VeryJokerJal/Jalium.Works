using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>A traditional note attached to a worksheet cell.</summary>
public sealed record WorksheetNote(Guid Id, string Author, string Text, bool IsPinned = false);

/// <summary>Sets the note at a cell, or removes it when <see cref="Note"/> is null.</summary>
public sealed record SetWorksheetNote(Guid SheetId, CellAddress Address, WorksheetNote? Note) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Note is null ? [SheetId] : [SheetId, Note.Id];
    internal override OfficeDocument Apply(OfficeDocument document) => WorksheetNotes.ApplyChanges(document, SheetId,
        [new KeyValuePair<CellAddress, WorksheetNote?>(Address, Note)]);
}

/// <summary>Updates the notes for multiple cells while preserving their existing identities.</summary>
public sealed record SetWorksheetNotes(Guid SheetId, ImmutableDictionary<CellAddress, WorksheetNote?> Notes) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, .. Notes.Values.OfType<WorksheetNote>().Select(note => note.Id)];
    internal override OfficeDocument Apply(OfficeDocument document) => WorksheetNotes.ApplyChanges(document, SheetId, Notes);
}

internal static class WorksheetNotes
{
    internal static OfficeDocument ApplyChanges(OfficeDocument document, Guid sheetId,
        IEnumerable<KeyValuePair<CellAddress, WorksheetNote?>> changes)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == sheetId);
        var sheet = workbook.Sheets[index];
        var notes = sheet.Notes.ToBuilder();
        foreach (var (address, note) in changes)
        {
            if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(changes), "备注的单元格地址无效。");
            var previous = notes.GetValueOrDefault(address);
            if (previous == note) continue;
            if (note is not null && sheet.CommentThreads.ContainsKey(address))
                throw new InvalidOperationException("该单元格已有线程批注。转换后可以编辑传统备注。");
            if (note is not null && (!IsValid(note) || previous is not null && previous.Id != note.Id))
                throw new InvalidDataException("备注的标识、作者或文字无效。修改备注时应保留原标识。");
            if (note is null) notes.Remove(address);
            else notes[address] = note;
        }
        var updated = notes.ToImmutable();
        if (ReferenceEquals(updated, sheet.Notes)) return workbook;
        var sheets = workbook.Sheets.SetItem(index, sheet with { Notes = updated });
        Validate(sheets);
        return workbook with { Sheets = sheets };
    }
    internal const int MaximumCount = 20_000;
    internal const int MaximumAuthorLength = 255;
    internal const int MaximumTextLength = 32_767;
    internal const int MaximumCharacters = 8 * 1024 * 1024;

    internal static bool IsValid(WorksheetNote note)
        => note.Id != Guid.Empty && !string.IsNullOrWhiteSpace(note.Author) && note.Author.Length <= MaximumAuthorLength &&
            !note.Author.Any(char.IsControl) && !IsThreadPlaceholderAuthor(note.Author) &&
            !string.IsNullOrWhiteSpace(note.Text) && note.Text.Length <= MaximumTextLength &&
            IsXmlText(note.Author) && IsXmlText(note.Text);

    internal static bool IsThreadPlaceholderAuthor(string author) => ThreadPlaceholderId(author) is not null;

    internal static Guid? ThreadPlaceholderId(string author)
    {
        const int wrappedGuidLength = 38;
        int position = author.IndexOf("tc=", StringComparison.OrdinalIgnoreCase);
        while (position >= 0 && position + 3 + wrappedGuidLength <= author.Length)
        {
            if (Guid.TryParseExact(author.AsSpan(position + 3, wrappedGuidLength), "B", out var id)) return id;
            position = author.IndexOf("tc=", position + 3, StringComparison.OrdinalIgnoreCase);
        }
        return null;
    }

    internal static bool IsXmlText(string text)
    {
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        int characters = 0;
        var ids = new HashSet<Guid>();
        foreach (var sheet in sheets)
        {
            if (sheet.Notes is null || sheet.Notes.Count > MaximumCount - ids.Count)
                throw new InvalidDataException("工作簿超出单元格备注数量预算。");
            foreach (var (address, note) in sheet.Notes)
            {
                if (!address.IsValid || note is null || !IsValid(note) || !ids.Add(note.Id))
                    throw new InvalidDataException("工作簿包含无效或重复的单元格备注。");
                characters += note.Author.Length + note.Text.Length;
                if (characters > MaximumCharacters)
                    throw new InvalidDataException("工作簿超出单元格备注文字预算。");
            }
        }
    }

    internal static Worksheet Rebase(Worksheet sheet, WorksheetStructureChange change)
    {
        var notes = Rebase(sheet.Notes, change);
        var threads = Rebase(sheet.CommentThreads, change);
        return notes == sheet.Notes && threads == sheet.CommentThreads ? sheet : sheet with { Notes = notes, CommentThreads = threads };
    }

    private static ImmutableDictionary<CellAddress, T> Rebase<T>(ImmutableDictionary<CellAddress, T> annotations, WorksheetStructureChange change)
    {
        if (annotations.IsEmpty || annotations.Keys.All(address => change.Coordinate(address) < change.Index)) return annotations;
        var moved = ImmutableDictionary.CreateBuilder<CellAddress, T>();
        foreach (var (address, annotation) in annotations)
        {
            if (change.MoveCoordinate(change.Coordinate(address)) is { } coordinate)
                moved.Add(change.At(address, coordinate), annotation);
            else if (change.Insert)
                throw new InvalidOperationException("插入会将已有批注或备注移出工作表边界。");
        }
        return moved.ToImmutable();
    }

    internal static Worksheet Sort(Worksheet sheet, CellRange area, IReadOnlyDictionary<int, int> moves, bool byColumn)
    {
        var notes = Sort(sheet.Notes, area, moves, byColumn);
        var threads = Sort(sheet.CommentThreads, area, moves, byColumn);
        return notes == sheet.Notes && threads == sheet.CommentThreads ? sheet : sheet with { Notes = notes, CommentThreads = threads };
    }

    private static ImmutableDictionary<CellAddress, T> Sort<T>(ImmutableDictionary<CellAddress, T> annotations,
        CellRange area, IReadOnlyDictionary<int, int> moves, bool byColumn)
    {
        if (annotations.IsEmpty || moves.Count == 0) return annotations;
        var moved = annotations.Where(item => area.Contains(item.Key) && moves.ContainsKey(Axis(item.Key))).ToArray();
        if (moved.Length == 0) return annotations;
        var result = annotations.RemoveRange(moved.Select(item => item.Key)).ToBuilder();
        foreach (var (address, annotation) in moved)
        {
            int destination = moves[Axis(address)];
            result.Add(byColumn ? new(address.Row, destination) : new(destination, address.Column), annotation);
        }
        return result.ToImmutable();

        int Axis(CellAddress cell) => byColumn ? cell.Column : cell.Row;
    }
}
