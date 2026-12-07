using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static Worksheet ReadChartSheet(PackageReader package, XElement definition, XElement sheet, string part,
        int index, WorksheetDrawingReadBudget budget, WorkbookColors palette, ImmutableArray<CompatibilityNotice>.Builder notices,
        bool bindsVba, PivotChartImport pivotCharts, out bool selected)
    {
        if (sheet.Name.LocalName != "chartsheet")
            throw new InvalidDataException("图表工作表部件的类型无效。");
        var properties = Child(sheet, "sheetPr");
        var views = Items(Child(sheet, "sheetViews"), "sheetView").ToArray();
        var view = views.FirstOrDefault(item => Integer(Attr(item, "workbookViewId"), 0) == 0);
        var tabColorElement = Child(properties, "tabColor");
        string? tabColor = palette.Resolve(tabColorElement);
        string? state = Attr(definition, "state");
        var protection = Child(sheet, "sheetProtection");
        bool unsupported = sheet.Elements().Any(item => item.Name.LocalName is not
                ("sheetPr" or "sheetViews" or "sheetProtection" or "pageMargins" or "pageSetup" or "headerFooter" or "drawing" or "legacyDrawingHF") &&
                !(item.Name == sheet.Name.Namespace + "extLst" && ContainsOnlyWorksheetPaperExtension(item))) ||
            properties is not null && (!HasOnlyAttributes(properties, bindsVba ? ["codeName"] : []) ||
                properties.Elements().Any(item => item != tabColorElement)) ||
            tabColorElement is not null && tabColor is null && !WorkbookColors.IsAutomatic(tabColorElement) ||
            state is not (null or "visible" or "hidden" or "veryHidden") ||
            views.Any(item => item.HasElements || !HasOnlyAttributes(item, "workbookViewId", "tabSelected", "zoomScale", "zoomToFit")) ||
            protection is not null && (protection.HasElements ||
                !HasOnlyAttributes(protection, "content", "objects", "password", "algorithmName", "hashValue", "saltValue", "spinCount"));
        int zoom = Integer(Attr(view, "zoomScale"), 100);
        if (zoom is < 10 or > 400)
        {
            unsupported = true;
            zoom = 100;
        }
        var print = ReadWorksheetPrinting(package, sheet, "", [], part, notices);
        if (print is not null && !WorksheetChartSheets.ValidPrintSettings(print))
        {
            unsupported = true;
            print = print with
            {
                ScalePercent = 100, FitWidth = 1, FitHeight = 1, FitToPages = false, PrintGridLines = false, PrintHeadings = false,
                CenterHorizontally = false, CenterVertically = false, Draft = false, PageOrder = WorksheetPageOrder.DownThenOver
            };
        }
        if (unsupported)
            notices.Add(Loss("XLS-CHARTSHEET-SETTINGS", part, "图表工作表的扩展视图、保护选项或其他设置需随原文件保留。"));
        var drawing = ReadWorksheetDrawing(package, sheet, part, index, budget, notices, chartSheet: true, pivotCharts: pivotCharts);
        selected = view is not null && Flag(view, "tabSelected");
        return new Worksheet(package.Identity($"sheet:{index}"), Attr(definition, "name") ?? $"Chart{index + 1}",
            ImmutableDictionary<CellAddress, Cell>.Empty)
        {
            Kind = WorksheetKind.ChartSheet,
            Visibility = state switch
            {
                "hidden" => WorksheetVisibility.Hidden, "veryHidden" => WorksheetVisibility.VeryHidden, _ => WorksheetVisibility.Visible
            },
            TabColor = tabColor,
            ChartSheetView = view is null || Attr(view, "zoomScale") is null && Attr(view, "zoomToFit") is null
                ? null : new WorksheetChartSheetView(zoom, Flag(view, "zoomToFit")),
            ChartSheetProtection = protection is null ? null : new(Flag(protection, "content"), Flag(protection, "objects"), ReadProtectionKey(protection)),
            PrintSettings = print,
            Charts = drawing.Charts,
            Drawings = drawing.Drawings,
            DrawingPassthrough = drawing.Passthrough
        };
    }

    private static void WriteChartSheet(PackageWriter package, string path, Worksheet sheet, int index,
        WorkbookCalculation calculation, ImmutableArray<WorkbookWindowView> windows, ref int chartId, string? codeName, PivotChartExport pivotCharts)
    {
        var relations = new List<(string Id, string Type, string Target)>();
        var protection = sheet.ChartSheetProtection;
        package.Add(path, new XElement(S + "chartsheet",
            WriteWorksheetProperties(sheet, filtered: false, codeName),
            WriteWindowSheetViews(sheet, windows),
            protection is not null ? new XElement(S + "sheetProtection", WriteProtectionKey(protection.Key),
                new XAttribute("content", protection.Content), new XAttribute("objects", protection.Objects)) : null,
            WriteWorksheetPrinting(sheet.PrintSettings, chartSheet: true),
            WriteWorksheetPageBands(sheet.PrintSettings?.PageBands),
            WriteWorksheetDrawing(package, sheet, index, calculation, relations, ref chartId, pivotCharts: pivotCharts),
            WriteWorksheetPageBandPictures(package, sheet.PrintSettings?.PageBands, index, relations),
            WriteWorksheetPaperExtension(sheet.PrintSettings, S) is { } paper ? new XElement(S + "extLst", paper) : null),
            SheetMime + "chartsheet+xml");
        if (relations.Count > 0) package.Relationships(path, relations, []);
    }
}
