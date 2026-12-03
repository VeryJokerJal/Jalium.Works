using Jalium.Works.Engine;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private static readonly (DocumentFormat Format, string Label)[] WorkbookDestinations =
    [
        (DocumentFormat.Xlsx, "Excel 工作簿"),
        (DocumentFormat.Xlsm, "启用宏的 Excel 工作簿"),
        (DocumentFormat.Xltx, "Excel 模板"),
        (DocumentFormat.Xltm, "启用宏的 Excel 模板"),
        (DocumentFormat.Xls, "Excel 97–2003 工作簿"),
        (DocumentFormat.Xlt, "Excel 97–2003 模板"),
        (DocumentFormat.Ods, "OpenDocument 电子表格"),
        (DocumentFormat.Works, "Works 文件"),
        (DocumentFormat.Csv, "CSV 文件"),
        (DocumentFormat.Tsv, "TSV 文件")
    ];

    private static DocumentFormat PreferredWorkbookSaveFormat(DocumentFormat? source, WorkbookDocument workbook)
    {
        if (workbook.VbaProject is { } project && !project.CanWrite(workbook.Sheets)) return DocumentFormat.Works;
        return source is { } format && (format.IsWorkbookPackage() || format == DocumentFormat.Ods) ? format :
            workbook.VbaProject is null ? DocumentFormat.Xlsx : DocumentFormat.Xlsm;
    }
}
