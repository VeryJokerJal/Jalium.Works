using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Reads the literal text and character runs at the given address. Merged cells resolve to the anchor.</summary>
    public static WorksheetRichText? GetCellRichText(WorksSession session, Guid sheetId, CellAddress address, long? revision = null)
    {
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var sheet = SheetForOutline(GetDocument(session, revision), sheetId);
        address = sheet.MergeAt(address)?.Anchor ?? address;
        var cell = sheet.Cells.GetValueOrDefault(address);
        if (cell is null || cell.IsFormula || FormulaValue.FromCell(cell) is not { Kind: FormulaValueKind.Text, Text: { } text }) return null;
        return cell.RichText ?? WorksheetRichText.FromPlainText(text);
    }

    /// <summary>Replaces a cell's literal text and character formatting as a single undoable, revision-checked edit.</summary>
    public static EditResult SetCellRichText(WorksSession session, Guid sheetId, CellAddress address, WorksheetRichText text,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(text);
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var snapshot = session.GetSnapshot(expectedRevision);
        var workbook = WorksheetManagement.Workbook(snapshot.Document);
        var sheet = SheetForOutline(workbook, sheetId);
        var edit = PlanCellRichText(sheet, address, text);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.rich-cell", [edit]));
    }

    internal static SetCells PlanCellRichText(Worksheet sheet, CellAddress address, WorksheetRichText text)
    {
        var anchor = sheet.MergeAt(address)?.Anchor ?? address;
        var current = sheet.Cells.GetValueOrDefault(anchor) ?? new Cell("");
        var cell = current.WithRichText(text);
        if (cell.Input != current.Input && cell.Input.AsSpan().IndexOfAny('\r', '\n') >= 0)
            cell = cell with { Style = (cell.Style ?? new()) with { WrapText = true, ShrinkToFit = false } };
        return new(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(anchor,
            cell.Input.Length == 0 ? cell.Style is null ? null : new Cell("", Style: cell.Style) : cell));
    }
}
