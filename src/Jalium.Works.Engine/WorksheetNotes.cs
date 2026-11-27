using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>A traditional note attached to a worksheet cell.</summary>
public sealed record WorksheetNote(Guid Id, string Author, string Text, bool IsPinned = false);

/// <summary>Sets the note at a cell, or removes it when <see cref="Note"/> is null.</summary>
public sealed record SetWorksheetNote(Guid SheetId, CellAddress Address, WorksheetNote? Note) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Note is null ? [SheetId] : [SheetId, Note.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Address.IsValid) throw new ArgumentOutOfRangeException(nameof(Address));
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var previous = sheet.Notes.GetValueOrDefault(Address);
        if (previous == Note) return workbook;
        if (Note is not null && (!WorksheetNotes.IsValid(Note) || previous is not null && previous.Id != Note.Id))
            throw new InvalidDataException("备注的标识、作者或文字无效。修改备注时应保留原标识。");
        var notes = Note is null ? sheet.Notes.Remove(Address) : sheet.Notes.SetItem(Address, Note);
        var sheets = workbook.Sheets.SetItem(index, sheet with { Notes = notes });
        WorksheetNotes.Validate(sheets);
        return workbook with { Sheets = sheets };
    }
}

internal static class WorksheetNotes
{
    internal const int MaximumCount = 20_000;
    internal const int MaximumAuthorLength = 255;
    internal const int MaximumTextLength = 32_767;
    internal const int MaximumCharacters = 8 * 1024 * 1024;

    internal static bool IsValid(WorksheetNote note)
        => note.Id != Guid.Empty && !string.IsNullOrWhiteSpace(note.Author) && note.Author.Length <= MaximumAuthorLength &&
            !note.Author.Any(char.IsControl) && !IsThreadPlaceholderAuthor(note.Author) &&
            !string.IsNullOrWhiteSpace(note.Text) && note.Text.Length <= MaximumTextLength &&
            IsXmlText(note.Author) && IsXmlText(note.Text);

    internal static bool IsThreadPlaceholderAuthor(string author)
    {
        const int wrappedGuidLength = 38;
        int position = author.IndexOf("tc=", StringComparison.OrdinalIgnoreCase);
        while (position >= 0 && position + 3 + wrappedGuidLength <= author.Length)
        {
            if (Guid.TryParseExact(author.AsSpan(position + 3, wrappedGuidLength), "B", out _)) return true;
            position = author.IndexOf("tc=", position + 3, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool IsXmlText(string text)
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
        if (sheet.Notes.IsEmpty || sheet.Notes.Keys.All(address => change.Coordinate(address) < change.Index)) return sheet;
        var notes = ImmutableDictionary.CreateBuilder<CellAddress, WorksheetNote>();
        foreach (var (address, note) in sheet.Notes)
        {
            if (change.MoveCoordinate(change.Coordinate(address)) is { } coordinate)
                notes.Add(change.At(address, coordinate), note);
            else if (change.Insert)
                throw new InvalidOperationException("插入会将已有备注移出工作表边界。");
        }
        return sheet with { Notes = notes.ToImmutable() };
    }

    internal static Worksheet Sort(Worksheet sheet, CellRange area, int first, int[] sortedRows)
    {
        if (sheet.Notes.IsEmpty) return sheet;
        var positions = new int[sortedRows.Length];
        for (int index = 0; index < sortedRows.Length; index++)
            positions[sortedRows[index] - first] = first + index;
        var moved = sheet.Notes.Where(item => item.Key.Row >= first && area.Contains(item.Key) &&
            positions[item.Key.Row - first] != item.Key.Row).ToArray();
        if (moved.Length == 0) return sheet;
        var notes = sheet.Notes.RemoveRange(moved.Select(item => item.Key)).ToBuilder();
        foreach (var (address, note) in moved)
            notes.Add(new CellAddress(positions[address.Row - first], address.Column), note);
        return sheet with { Notes = notes.ToImmutable() };
    }
}
