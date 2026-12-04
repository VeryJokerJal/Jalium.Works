using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentSpreadsheet
{
    private sealed partial class Reader
    {
        private WorksheetPrintSettings? ReadPrint(XElement table, string sheet)
        {
            var named = _styles.Inheritance("table", Attr(table, Table + "style-name"))
                .Select(item => Attr(item, Style + "master-page-name")).FirstOrDefault(name => name is not null);
            var pages = styles?.Element(Office + "master-styles");
            var master = named is null ? null : pages?.Elements(Style + "master-page")
                .FirstOrDefault(item => Attr(item, Style + "name") == named);
            string? layoutName = Attr(master, Style + "page-layout-name");
            var layout = layoutName is null ? null : styles?.Element(Office + "automatic-styles")?.Elements(Style + "page-layout")
                .FirstOrDefault(item => Attr(item, Style + "name") == layoutName)?.Element(Style + "page-layout-properties");
            var settings = new WorksheetPrintSettings();
            string? rawRange = Attr(table, Table + "print-ranges");
            if (rawRange is not null)
            {
                if (WorkbookReferences.TryReadOpenPrintRanges(rawRange, SheetName, sheet, out var areas))
                    settings = settings with { PrintAreas = areas };
                else Loss("ODS-PRINT", sheet, "无法定位的打印区域需要源文件保留。");
            }
            if (table.Elements().Any(item => item.Name == Table + "table-header-rows" || item.Name == Table + "table-header-columns") ||
                master?.Elements().Any(item => item.HasElements) == true || Attr(table, Table + "print") == "false")
                Loss("ODS-PRINT", sheet, "重复打印标题、页眉页脚与跳过工作表的设置需要原件保留。");
            if (layout is null) return settings.PrintAreas.IsEmpty ? null : settings;
            var direction = Attr(layout, Style + "print-orientation") == "landscape" ? WorksheetPageOrientation.Landscape : WorksheetPageOrientation.Portrait;
            string? storedWidth = Attr(layout, Fo + "page-width"), storedHeight = Attr(layout, Fo + "page-height");
            double width = Length(storedWidth), height = Length(storedHeight);
            var paper = settings.Paper;
            WorksheetPaperDimensions? customPaper = null;
            if (storedWidth is not null || storedHeight is not null)
            {
                var candidate = Enum.GetValues<WorksheetPaperSize>().Select(kind => (Paper: kind,
                    Size: (settings with { Paper = kind, Orientation = direction }).PaperPoints()))
                    .FirstOrDefault(item => Math.Abs(width - item.Size.Width) < .01 && Math.Abs(height - item.Size.Height) < .01);
                if (candidate.Size.Width > 0) paper = candidate.Paper;
                else
                {
                    double widthMm = Millimeters(storedWidth, width), heightMm = Millimeters(storedHeight, height);
                    var dimensions = direction == WorksheetPageOrientation.Landscape
                        ? new WorksheetPaperDimensions(heightMm, widthMm) : new WorksheetPaperDimensions(widthMm, heightMm);
                    if (dimensions.IsValid) customPaper = dimensions;
                    else Loss("ODS-PRINT", sheet, "源纸张尺寸无效，显示使用默认纸型。");
                }
            }
            string[] print = Attr(layout, Style + "print")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            var margins = new WorksheetPageMargins(Margin("left", settings.Margins.Left), Margin("top", settings.Margins.Top),
                Margin("right", settings.Margins.Right), Margin("bottom", settings.Margins.Bottom));
            string? scaling = Attr(layout, Style + "scale-to");
            int scale = scaling?.EndsWith('%') == true ? Integer(scaling[..^1], 100) : 100;
            if (Attr(layout, Style + "scale-to-pages") is { } fit && Integer(fit) > 0)
                Loss("ODS-PRINT", sheet, "按页数缩放的规则需要原件保留。");
            settings = settings with
            {
                Paper = paper, CustomPaper = customPaper, Orientation = direction, Margins = margins,
                ScalePercent = Math.Clamp(scale, 10, 400),
                PrintGridLines = print.Contains("grid"), PrintHeadings = print.Contains("headers"),
                CenterHorizontally = Attr(layout, Style + "table-centering") is "horizontal" or "both",
                CenterVertically = Attr(layout, Style + "table-centering") is "vertical" or "both",
                PageOrder = Attr(layout, Style + "print-page-order") == "ltr" ? WorksheetPageOrder.OverThenDown : WorksheetPageOrder.DownThenOver
            };
            try { WorksheetPrintSettings.Validate(settings); }
            catch (InvalidOperationException)
            {
                Loss("ODS-PRINT", sheet, "源边距超出可打印区域，编辑器使用默认边距。");
                settings = settings with { Margins = settings.DefaultMarginsForPaper() };
            }
            return settings;

            double Margin(string side, double fallback) =>
                Length(Attr(layout, Fo + ("margin-" + side)) ?? Attr(layout, Fo + "margin")) is >= 0 and var value
                    ? value / 72 : fallback;

            static double Millimeters(string? source, double points) => source?.Trim() is { } text && text.EndsWith("mm", StringComparison.Ordinal)
                ? Real(text[..^2]) : points / WorksheetPaperDimensions.PointsPerMillimeter;
        }
    }

    private static XElement PageLayout(string name, WorksheetPrintSettings settings)
    {
        var (width, height) = settings.PaperPoints();
        var (widthValue, heightValue) = settings.CustomPaper is not { } paper ? (Point(width), Point(height)) :
            settings.Orientation == WorksheetPageOrientation.Landscape
                ? (Millimeters(paper.HeightMillimeters), Millimeters(paper.WidthMillimeters))
                : (Millimeters(paper.WidthMillimeters), Millimeters(paper.HeightMillimeters));
        return new(Style + "page-layout", Attribute(Style + "name", name),
            new XElement(Style + "page-layout-properties", Attribute(Fo + "page-width", widthValue),
                Attribute(Fo + "page-height", heightValue),
                Attribute(Style + "print-orientation", settings.Orientation == WorksheetPageOrientation.Landscape ? "landscape" : "portrait"),
                Attribute(Fo + "margin-top", Point(settings.Margins.Top * 72)), Attribute(Fo + "margin-bottom", Point(settings.Margins.Bottom * 72)),
                Attribute(Fo + "margin-left", Point(settings.Margins.Left * 72)), Attribute(Fo + "margin-right", Point(settings.Margins.Right * 72)),
                Attribute(Style + "scale-to", settings.ScalePercent.ToString(Invariant) + "%"),
                Attribute(Style + "table-centering", settings.CenterHorizontally ? settings.CenterVertically ? "both" : "horizontal" :
                    settings.CenterVertically ? "vertical" : "none"),
                Attribute(Style + "print-page-order", settings.PageOrder == WorksheetPageOrder.OverThenDown ? "ltr" : "ttb"),
                Attribute(Style + "print", "objects charts drawings" + (settings.PrintGridLines ? " grid" : "") + (settings.PrintHeadings ? " headers" : ""))));

        static string Millimeters(double value) => value.ToString("0.#################", Invariant) + "mm";
    }
}
