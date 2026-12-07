using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static (WorkbookCalculationMode Mode, long Revision) ReadWorkbookCalculationProperties(XElement book)
    {
        var properties = Child(book, "calcPr");
        var mode = Attr(properties, "calcMode") switch
        {
            "manual" => WorkbookCalculationMode.Manual,
            "autoNoTable" => WorkbookCalculationMode.AutomaticExceptDataTables,
            _ => WorkbookCalculationMode.Automatic
        };
        bool pending = mode == WorkbookCalculationMode.Manual &&
            (Attr(properties, "calcCompleted") is "0" or "false" || Attr(properties, "fullCalcOnLoad") is "1" or "true");
        return (mode, pending ? 1 : 0);
    }

    private static XElement WriteWorkbookCalculationProperties(WorkbookDocument book, WorkbookCalculation calculation)
    {
        var properties = new XElement(S + "calcPr", new XAttribute("calcId", 0));
        properties.SetAttributeValue("calcMode", OpenXmlCalculationMode(book.CalculationMode));
        if (book.CalculationMode == WorkbookCalculationMode.Manual)
        {
            properties.SetAttributeValue("calcOnSave", 0);
            properties.SetAttributeValue("calcCompleted", ManualCalculationPending(book, calculation) ? 0 : 1);
        }
        else properties.SetAttributeValue("fullCalcOnLoad", 1);
        return properties;
    }

    private static string? OpenXmlCalculationMode(WorkbookCalculationMode mode) => mode switch
    {
        WorkbookCalculationMode.Manual => "manual",
        WorkbookCalculationMode.AutomaticExceptDataTables => "autoNoTable",
        _ => null
    };

    private static bool ManualCalculationPending(WorkbookDocument book, WorkbookCalculation calculation) =>
        book.Sheets.Any(sheet => sheet.Cells.Any(entry => entry.Value.IsFormula &&
            calculation.Inspect(sheet.Id, entry.Key).NeedsRecalculation));

    private static void PatchWorkbookCalculationProperties(XElement workbook, WorkbookDocument book, bool modeChanged)
    {
        var properties = Child(workbook, "calcPr");
        if (properties is null)
        {
            _ = RequestWorkbookCalculation(workbook);
            properties = Child(workbook, "calcPr")!;
        }
        if (modeChanged)
        {
            properties.SetAttributeValue("calcMode", OpenXmlCalculationMode(book.CalculationMode));
            properties.SetAttributeValue("calcOnSave", book.CalculationMode == WorkbookCalculationMode.Manual ? "0" : null);
        }
        if (book.CalculationMode == WorkbookCalculationMode.Manual)
        {
            properties.SetAttributeValue("fullCalcOnLoad", 0);
            properties.SetAttributeValue("calcCompleted", ManualCalculationPending(book, new WorkbookCalculation(book)) ? 0 : 1);
        }
        else
        {
            properties.SetAttributeValue("calcCompleted", null);
            properties.SetAttributeValue("fullCalcOnLoad", 1);
        }
    }
}
