using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Optional alignment changes for a cell or selection.</summary>
public readonly record struct ExcelCellAlignment(CellHorizontalAlignment? Horizontal = null, CellVerticalAlignment? Vertical = null,
    int? Indent = null, bool? WrapText = null, bool? ShrinkToFit = null, int? Rotation = null)
{
    internal CellStyle Apply(CellStyle style) => style with
    {
        HorizontalAlignment = Horizontal ?? style.HorizontalAlignment,
        VerticalAlignment = Vertical ?? style.VerticalAlignment,
        Indent = Indent ?? style.Indent,
        WrapText = WrapText ?? style.WrapText,
        ShrinkToFit = ShrinkToFit ?? style.ShrinkToFit,
        TextRotation = Rotation ?? style.TextRotation
    };
}

public static partial class ExcelSdk
{
    /// <summary>Updates the supplied alignment properties in one undoable edit.</summary>
    public static EditResult SetCellAlignment(WorksSession session, Guid sheetId, CellRange range, ExcelCellAlignment alignment,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var edit = PrepareCellAlignment(SheetForOutline(workbook, sheetId), WorksheetSelection.Single(range), alignment);
        return session.ApplyCommands(new(workbook.Id, snapshot.Revision, Guid.NewGuid(), "excel.cellAlignment", [edit]));
    }

    /// <summary>Clears explicit row sizes and measures the affected rows from their displayed contents.</summary>
    public static EditResult RestoreAutomaticRowHeight(WorksSession session, Guid sheetId, CellRange range, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "excel.automaticRowHeight",
            [new RestoreWorksheetAutomaticRowHeight(sheetId, [range])]));
    }

    /// <summary>Gets the effective row height in points, including font measurement and wrap.</summary>
    public static double GetEffectiveRowHeight(WorksSession session, Guid sheetId, int row, long? revision = null)
    {
        if (row is < 0 or >= CellAddress.RowCount) throw new ArgumentOutOfRangeException(nameof(row));
        var workbook = GetDocument(session, revision);
        var sheet = SheetForOutline(workbook, sheetId);
        var calculation = new WorkbookCalculation(workbook);
        var layout = DocumentOutput.CreateWorksheetGeometry(sheet, calculation, calculation.GetRowVisibility(sheetId),
            calculation.GetColumnVisibility(sheetId));
        return (layout.RowPosition(row + 1) - layout.RowPosition(row)) * WorksheetGridLayout.PointsPerPixel;
    }

    internal static SetCells PrepareCellAlignment(Worksheet sheet, WorksheetSelection selection, ExcelCellAlignment alignment)
    {
        if (selection.CellCount > MaximumFormattedCells)
            throw new ArgumentOutOfRangeException(nameof(selection), "一次最多可设置 20,000 个单元格的对齐格式。");
        if (!alignment.Apply(new()).IsTextLayoutValid())
            throw new ArgumentOutOfRangeException(nameof(alignment), "对齐、缩进或文字方向无效。");
        if (alignment.Horizontal == CellHorizontalAlignment.CenterAcross && sheet.Merges.Any(merge => selection.Intersects(merge.Range)))
            throw new InvalidOperationException($"请先取消「{sheet.Name}」中的合并单元格，再设置跨列居中。");
        var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        foreach (var address in selection.Addresses())
        {
            var cell = sheet.Cells.GetValueOrDefault(address);
            var style = alignment.Apply(cell?.Style ?? new());
            CellStyle? stored = style == new CellStyle() ? null : style;
            if (stored != cell?.Style)
                changes[address] = (cell ?? new("")) with { Style = stored };
        }
        return new(sheet.Id, changes.ToImmutable());
    }
}
