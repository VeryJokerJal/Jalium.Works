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
                string? range = WorkbookReferences.ReadOpenRange(rawRange, SheetName, sheet);
                if (range is not null && WorksheetPrintSettings.TryParseArea(range[(range.LastIndexOf('!') + 1)..], out var area))
                    settings = settings with { PrintArea = area };
                else Loss("ODS-PRINT", sheet, "多个打印区域或特殊打印地址需要源文件保留。");
            }
            if (table.Elements().Any(item => item.Name == Table + "table-header-rows" || item.Name == Table + "table-header-columns") ||
                master?.Elements().Any(item => item.HasElements) == true || Attr(table, Table + "print") == "false")
                Loss("ODS-PRINT", sheet, "重复打印标题、页眉页脚与跳过工作表的设置需要原件保留。");
            if (layout is null) return settings.PrintArea is null ? null : settings;
            var direction = Attr(layout, Style + "print-orientation") == "landscape" ? WorksheetPageOrientation.Landscape : WorksheetPageOrientation.Portrait;
            double width = Length(Attr(layout, Fo + "page-width")), height = Length(Attr(layout, Fo + "page-height"));
            var paper = settings.Paper;
            if (double.IsFinite(width) && double.IsFinite(height))
            {
                var candidate = Enum.GetValues<WorksheetPaperSize>().Select(kind => (Paper: kind,
                    Size: (settings with { Paper = kind, Orientation = direction }).PaperPoints()))
                    .FirstOrDefault(item => Math.Abs(width - item.Size.Width) < 2 && Math.Abs(height - item.Size.Height) < 2);
                if (candidate.Size.Width > 0) paper = candidate.Paper;
                else Loss("ODS-PRINT", sheet, "自定义纸型需要源文件保留。");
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
                Paper = paper, Orientation = direction, Margins = margins,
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
                settings = settings with { Margins = new() };
            }
            return settings;

            double Margin(string side, double fallback) =>
                Length(Attr(layout, Fo + ("margin-" + side)) ?? Attr(layout, Fo + "margin")) is >= 0 and var value
                    ? value / 72 : fallback;
        }
    }

    private static XElement PageLayout(string name, WorksheetPrintSettings settings)
    {
        var (width, height) = settings.PaperPoints();
        return new(Style + "page-layout", Attribute(Style + "name", name),
            new XElement(Style + "page-layout-properties", Attribute(Fo + "page-width", Point(width)),
                Attribute(Fo + "page-height", Point(height)),
                Attribute(Style + "print-orientation", settings.Orientation == WorksheetPageOrientation.Landscape ? "landscape" : "portrait"),
                Attribute(Fo + "margin-top", Point(settings.Margins.Top * 72)), Attribute(Fo + "margin-bottom", Point(settings.Margins.Bottom * 72)),
                Attribute(Fo + "margin-left", Point(settings.Margins.Left * 72)), Attribute(Fo + "margin-right", Point(settings.Margins.Right * 72)),
                Attribute(Style + "scale-to", settings.ScalePercent.ToString(Invariant) + "%"),
                Attribute(Style + "table-centering", settings.CenterHorizontally ? settings.CenterVertically ? "both" : "horizontal" :
                    settings.CenterVertically ? "vertical" : "none"),
                Attribute(Style + "print-page-order", settings.PageOrder == WorksheetPageOrder.OverThenDown ? "ltr" : "ttb"),
                Attribute(Style + "print", "objects charts drawings" + (settings.PrintGridLines ? " grid" : "") + (settings.PrintHeadings ? " headers" : ""))));
    }
}
