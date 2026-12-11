using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    internal (Guid ActiveSheetId, ImmutableArray<Guid> SheetIds, ImmutableArray<CellRange> Areas) CapturePrintView(
        WorkbookDocument workbook)
    {
        var tabs = Session?.GetWorksheetTabs(ScopedWorkbookWindowId) ?? WorksheetTabs.Normalize(workbook, workbook.TabSelection);
        var areas = tabs.ActiveSheetId == ActiveSheet?.Id && _grid is { } grid ? grid.SelectionSet.Areas : [];
        return (tabs.ActiveSheetId, tabs.SelectedSheetIds, areas);
    }
}
