using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    internal const int MaximumFormattedCells = 20_000;

    /// <summary>Applies a spreadsheet number-format code in one edit. A null code selects General.</summary>
    public static EditResult SetNumberFormat(WorksSession session, Guid sheetId, CellRange range, string? code, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var command = PrepareNumberFormat(SheetForOutline(workbook, sheetId), range, code);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "excel.numberFormat", [command]));
    }

    /// <summary>Gets the same formatted value and section color used by the grid for a workbook revision.</summary>
    public static WorksheetNumberPresentation GetCellPresentation(WorksSession session, Guid sheetId, CellAddress address,
        CultureInfo? culture = null, long? revision = null)
    {
        var workbook = GetDocument(session, revision);
        _ = SheetForOutline(workbook, sheetId);
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var calculation = new WorkbookCalculation(workbook);
        var appearance = calculation.GetCellAppearance(sheetId, address);
        var result = calculation.Inspect(sheetId, address).DisplayValue.Present(appearance.Style, culture, workbook.DateSystem);
        return result with { Color = appearance.ConditionalColor ?? result.Color ?? appearance.Style?.Color };
    }

    internal static SetCells PrepareNumberFormat(Worksheet sheet, CellRange range, string? code)
    {
        if (!range.Start.IsValid || !range.End.IsValid || range.Count > DocumentValidation.MaximumCells)
            throw new ArgumentOutOfRangeException(nameof(range), "选区超出工作表单元格容量。");
        return PrepareNumberFormat(sheet, WorksheetSelection.Single(range), code);
    }

    internal static SetCells PrepareNumberFormat(Worksheet sheet, WorksheetSelection selection, string? code)
    {
        if (selection.CellCount > DocumentValidation.MaximumCells)
            throw new ArgumentOutOfRangeException(nameof(selection), "选区超出工作表单元格容量。");
        if (code is not null && !WorksheetNumberFormatting.SupportsCode(code))
            throw new ArgumentException("格式代码含有当前未支持的标记，或分段语法有误。", nameof(code));

        var updates = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        foreach (var address in selection.Addresses())
        {
            var prior = sheet.Cells.GetValueOrDefault(address);
            var style = WorksheetNumberFormatting.ApplyCode(prior?.Style ?? new(), code);
            CellStyle? stored = style == new CellStyle() ? null : style;
            if (prior?.Style != stored) updates.Add(address, (prior ?? new("")) with { Style = stored });
        }
        return new(sheet.Id, updates.ToImmutable());
    }
}
