using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Hides or shows the selected rows or columns independently of filters and outline groups.</summary>
    public static EditResult SetAxisVisibility(WorksSession session, Guid sheetId, WorksheetAxis axis, WorksheetSelection selection,
        bool hidden, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return ApplyDimensions(session, sheetId, expectedRevision, "excel.axisVisibility",
            (sheet, _) => new SetWorksheetAxisVisibility(sheet.Id, axis, selection.Areas, hidden));
    }

    /// <summary>Sets the selected columns in XLSX character units. Null restores the default width.</summary>
    public static EditResult SetColumnWidth(WorksSession session, Guid sheetId, WorksheetSelection selection, double? width,
        long? expectedRevision = null) =>
        ApplyDimensions(session, sheetId, expectedRevision, "excel.columnWidth",
            (sheet, _) => PrepareAxisSizes(sheet, WorksheetAxis.Column, selection, width));

    /// <summary>Sets the selected rows in points. Null restores automatic height.</summary>
    public static EditResult SetRowHeight(WorksSession session, Guid sheetId, WorksheetSelection selection, double? heightPoints,
        long? expectedRevision = null) =>
        ApplyDimensions(session, sheetId, expectedRevision, "excel.rowHeight",
            (sheet, _) => PrepareAxisSizes(sheet, WorksheetAxis.Row, selection, heightPoints));

    /// <summary>Fits the selected columns to their displayed cell values, keeping empty columns at their current widths.</summary>
    public static EditResult AutoFitColumns(WorksSession session, Guid sheetId, WorksheetSelection selection,
        long? expectedRevision = null) =>
        ApplyDimensions(session, sheetId, expectedRevision, "excel.autoFitColumns",
            (sheet, workbook) => PrepareAutoFit(sheet, new WorkbookCalculation(workbook), WorksheetAxis.Column, selection));

    /// <summary>Restores content-based height for the selected rows using their current column widths.</summary>
    public static EditResult AutoFitRows(WorksSession session, Guid sheetId, WorksheetSelection selection,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return ApplyDimensions(session, sheetId, expectedRevision, "excel.automaticRowHeight",
            (sheet, _) => new RestoreWorksheetAutomaticRowHeight(sheet.Id, selection.Areas));
    }

    /// <summary>Gets the effective width in logical pixels at 96 DPI. Hidden columns have zero visible width.</summary>
    public static double GetEffectiveColumnWidth(WorksSession session, Guid sheetId, int column, long? revision = null)
    {
        if (column is < 0 or >= CellAddress.ColumnCount) throw new ArgumentOutOfRangeException(nameof(column));
        var workbook = GetDocument(session, revision);
        var sheet = SheetForOutline(workbook, sheetId);
        var calculation = new WorkbookCalculation(workbook);
        var geometry = new WorksheetGridLayout(sheet, null, calculation.GetColumnVisibility(sheetId), null,
            DocumentOutput.WorksheetDigitWidth(calculation));
        return geometry.ColumnPosition(column + 1) - geometry.ColumnPosition(column);
    }

    private static EditResult ApplyDimensions(WorksSession session, Guid sheetId, long? expectedRevision, string operation,
        Func<Worksheet, WorkbookDocument, DocumentEdit> prepare)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var edit = prepare(SheetForOutline(workbook, sheetId), workbook);
        return session.ApplyCommands(new(workbook.Id, snapshot.Revision, Guid.NewGuid(), operation, [edit]));
    }

    internal static DocumentEdit PrepareAutoFit(Worksheet sheet, WorkbookCalculation calculation, WorksheetAxis axis,
        WorksheetSelection selection, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return axis == WorksheetAxis.Row ? new RestoreWorksheetAutomaticRowHeight(sheet.Id, selection.Areas) :
            new SetWorksheetAxisSizes(sheet.Id, WorksheetAxis.Column, DocumentOutput.AutoFitWorksheetColumns(sheet, calculation, selection, token));
    }

    internal static SetWorksheetAxisSizes PrepareAxisSizes(Worksheet sheet, WorksheetAxis axis, WorksheetSelection selection, double? size)
    {
        ArgumentNullException.ThrowIfNull(selection);
        bool rows = axis == WorksheetAxis.Row;
        var sizes = ImmutableDictionary.CreateBuilder<int, double?>();
        if (size is null)
        {
            var positions = rows ? sheet.RowHeights.Keys.Concat(sheet.AutomaticRowHeights?.Keys ?? []) : sheet.ColumnWidths.Keys;
            foreach (int position in positions)
                if (rows ? selection.HasSelectedRow(position) : selection.HasSelectedColumn(position)) sizes[position] = null;
        }
        else
        {
            var spans = selection.Areas.Select(area => rows ? (First: area.Top, Last: area.Bottom) : (First: area.Left, Last: area.Right))
                .OrderBy(span => span.First);
            int previousEnd = -1;
            foreach (var (first, last) in spans)
            {
                for (int position = Math.Max(first, previousEnd + 1); position <= last; position++)
                {
                    if (rows && sizes.Count >= WorksheetGridLayout.MaximumRowHeights)
                        throw new InvalidOperationException("所选行超过自定义行高的存储容量。");
                    sizes.Add(position, size);
                }
                previousEnd = Math.Max(previousEnd, last);
            }
        }
        return new(sheet.Id, axis, sizes.ToImmutable());
    }
}
