using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private void ChangeDateSystem(string mode)
    {
        CommitPendingInput();
        if (CanEdit && Enum.TryParse<WorkbookDateSystem>(mode, out var dateSystem))
            Execute(new SetWorkbookDateSystem(dateSystem));
    }

    private Cell? CellFromText(Worksheet sheet, CellAddress address, Cell? previous, string text, CellValueKind kind)
        => ExcelSdk.ConvertCellText(sheet, address, previous, text, kind, _workbook?.DateSystem ?? WorkbookDateSystem.Excel1900,
            _calculation, CultureInfo.CurrentCulture);
}
