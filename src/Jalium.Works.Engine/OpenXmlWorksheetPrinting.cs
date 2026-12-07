using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string PrintAreaName = "_xlnm.Print_Area";
    private const string PrintTitlesName = "_xlnm.Print_Titles";

    internal static bool IsWorksheetPrintName(string? name) =>
        string.Equals(name, PrintAreaName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, PrintTitlesName, StringComparison.OrdinalIgnoreCase);

    private static bool IsPrintArea(XElement name) =>
        string.Equals(Attr(name, "name"), PrintAreaName, StringComparison.OrdinalIgnoreCase);

    private static bool CanPatchWorksheetPrintAreas(XElement workbook, IEnumerable<XElement> names, string sheet)
    {
        var areas = names.Where(IsPrintArea).Take(2).ToArray();
        return !workbook.Elements(workbook.Name.Namespace + "definedNames").Skip(1).Any() &&
            (areas.Length == 0 || areas is [var area] && !area.HasElements &&
                TryPrintReferences(area.Value, sheet, out var references) && WorksheetPrintSettings.TryParseAreas(references, out _));
    }

    private static WorksheetPrintSettings? ReadWorksheetPrinting(PackageReader package, XElement sheet, string sheetName,
        IEnumerable<XElement> names, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var properties = Child(Child(sheet, "sheetPr"), "pageSetUpPr");
        var options = Child(sheet, "printOptions");
        var margins = Child(sheet, "pageMargins");
        var setup = Child(sheet, "pageSetup");
        var bands = ReadWorksheetPageBands(package, sheet, part, notices);
        var customPaper = ReadWorksheetCustomPaper(package, sheet, setup, part, notices);
        var rowBreaks = ReadWorksheetBreaks(sheet, rows: true, part, notices);
        var columnBreaks = ReadWorksheetBreaks(sheet, rows: false, part, notices);
        var definitions = names.ToArray();
        if (properties is null && options is null && margins is null && setup is null && bands is null &&
            customPaper is null && definitions.Length == 0 && rowBreaks.IsEmpty && columnBreaks.IsEmpty) return null;

        string? paper = Attr(setup, "paperSize"), orientation = Attr(setup, "orientation"), order = Attr(setup, "pageOrder");
        bool unsupported = customPaper is null && !WorksheetPrinterSettings.IsCustomPaperCode(Integer(paper, -1)) &&
            paper is not (null or "1" or "5" or "8" or "9" or "11") ||
            orientation is not (null or "default" or "portrait" or "landscape") || order is not (null or "downThenOver" or "overThenDown") ||
            properties is not null && (!HasOnlyAttributes(properties, "fitToPage", "autoPageBreaks") || Attr(properties, "autoPageBreaks") is "0" or "false") ||
            options is not null && !HasOnlyAttributes(options, "headings", "gridLines", "gridLinesSet", "horizontalCentered", "verticalCentered") ||
            margins is not null && !HasOnlyAttributes(margins, "left", "right", "top", "bottom", "header", "footer") ||
            setup is not null && (!HasOnlyAttributes(setup, "paperSize", "paperWidth", "paperHeight", "paperUnits",
                "orientation", "scale", "fitToWidth", "fitToHeight", "pageOrder", "blackAndWhite", "draft", "usePrinterDefaults", "firstPageNumber", "useFirstPageNumber") ||
                Attr(setup, "usePrinterDefaults") is "1" or "true");
        var settings = new WorksheetPrintSettings
        {
            Paper = paper switch { "1" => WorksheetPaperSize.Letter, "5" => WorksheetPaperSize.Legal, "8" => WorksheetPaperSize.A3,
                "11" => WorksheetPaperSize.A5, _ => WorksheetPaperSize.A4 },
            CustomPaper = customPaper,
            Orientation = orientation == "landscape" ? WorksheetPageOrientation.Landscape : WorksheetPageOrientation.Portrait,
            Margins = new(PrintMeasure("left", .7), PrintMeasure("top", .75), PrintMeasure("right", .7), PrintMeasure("bottom", .75),
                PrintMeasure("header", .3), PrintMeasure("footer", .3)),
            ScalePercent = PrintCount("scale", 100, 10, 400),
            FitToPages = Flag(properties, "fitToPage"),
            FitWidth = PrintCount("fitToWidth", 1, 0, 999),
            FitHeight = PrintCount("fitToHeight", 1, 0, 999),
            PageOrder = order == "overThenDown" ? WorksheetPageOrder.OverThenDown : WorksheetPageOrder.DownThenOver,
            PrintGridLines = Flag(options, "gridLines"),
            PrintHeadings = Flag(options, "headings"),
            Monochrome = Flag(setup, "blackAndWhite"),
            Draft = Flag(setup, "draft"),
            ManualRowBreaks = rowBreaks,
            ManualColumnBreaks = columnBreaks,
            CenterHorizontally = Flag(options, "horizontalCentered"),
            CenterVertically = Flag(options, "verticalCentered"),
            FirstPageNumber = Flag(setup, "useFirstPageNumber") ? PrintCount("firstPageNumber", 1, 1, 100_000) : null,
            PageBands = bands
        };
        var nameKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            string name = Attr(definition, "name")!;
            if (!nameKinds.Add(name) || !TryPrintReferences(definition.Value, sheetName, out var ranges))
            {
                unsupported = true;
                continue;
            }
            if (string.Equals(name, PrintAreaName, StringComparison.OrdinalIgnoreCase))
            {
                if (WorksheetPrintSettings.TryParseAreas(ranges, out var areas)) settings = settings with { PrintAreas = areas };
                else unsupported = true;
                continue;
            }
            foreach (string range in ranges)
            {
                if (settings.RepeatRows is null && WorksheetPrintSpan.TryParseRows(range, out var rows)) settings = settings with { RepeatRows = rows };
                else if (settings.RepeatColumns is null && WorksheetPrintSpan.TryParseColumns(range, out var columns)) settings = settings with { RepeatColumns = columns };
                else unsupported = true;
            }
        }
        var (width, height) = settings.PaperPoints();
        var edges = settings.Margins;
        if ((edges.Left + edges.Right) * 72 >= width || (edges.Top + edges.Bottom) * 72 >= height)
        {
            settings = settings with { Margins = settings.DefaultMarginsForPaper() };
            unsupported = true;
        }
        if (settings.FitToPages && settings.FitWidth == 0 && settings.FitHeight == 0)
        {
            settings = settings with { FitToPages = false };
            unsupported = true;
        }
        if (unsupported) notices.Add(Loss("XLS-PRINT-SETUP", part, "部分打印机设置、区域或重复标题需要在源文件中保留。"));
        return settings;

        bool Flag(XElement? node, string name)
        {
            string? raw = Attr(node, name);
            if (raw is null or "0" or "false") return false;
            if (raw is "1" or "true") return true;
            unsupported = true;
            return false;
        }

        int PrintCount(string name, int fallback, int minimum, int maximum)
        {
            string? raw = Attr(setup, name);
            if (raw is null) return fallback;
            if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value >= minimum && value <= maximum) return value;
            unsupported = true;
            return fallback;
        }

        double PrintMeasure(string name, double fallback)
        {
            string? raw = Attr(margins, name);
            if (raw is null) return fallback;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) && value >= 0) return value;
            unsupported = true;
            return fallback;
        }
    }

    private static bool TryPrintReferences(string formula, string sheetName, out List<string> ranges)
    {
        ranges = [];
        formula = formula.Trim().TrimStart('=');
        bool quoted = false;
        int first = 0;
        for (int i = 0; i <= formula.Length; i++)
        {
            if (i < formula.Length)
            {
                if (formula[i] == '\'') quoted = !quoted;
                if (formula[i] != ',' || quoted) continue;
            }
            if (quoted) return false;
            string reference = formula[first..i].Trim();
            int separator = reference.LastIndexOf('!');
            if (separator < 1) return false;
            string qualifier = reference[..separator];
            if (qualifier.Length > 1 && qualifier[0] == '\'' && qualifier[^1] == '\'')
                qualifier = qualifier[1..^1].Replace("''", "'", StringComparison.Ordinal);
            if (!string.Equals(qualifier, sheetName, StringComparison.OrdinalIgnoreCase)) return false;
            ranges.Add(reference[(separator + 1)..]);
            first = i + 1;
        }
        return ranges.Count != 0;
    }

    private static XElement? WriteWorksheetProperties(Worksheet sheet, bool filtered, string? codeName) =>
        codeName is null && !filtered && sheet.PrintSettings is not { FitToPages: true } && sheet.Outline is null && sheet.TabColor is null
            ? null : new XElement(S + "sheetPr",
            codeName is null ? null : new XAttribute("codeName", codeName),
            filtered ? new XAttribute("filterMode", 1) : null,
            WriteWorksheetTabColor(S, sheet.TabColor),
            WriteWorksheetOutlineProperties(sheet.Outline),
            sheet.PrintSettings is { FitToPages: true } ? new XElement(S + "pageSetUpPr", new XAttribute("fitToPage", 1)) : null);

    private static XElement? WriteWorksheetTabColor(XNamespace ns, string? color) =>
        color is null ? null : new XElement(ns + "tabColor", new XAttribute("rgb", "FF" + color[1..].ToUpperInvariant()));

    private static IEnumerable<XElement> WriteWorksheetPrinting(WorksheetPrintSettings? settings, bool chartSheet = false)
    {
        if (settings is null) yield break;
        if (!chartSheet)
            yield return new XElement(S + "printOptions", new XAttribute("gridLines", settings.PrintGridLines),
                new XAttribute("gridLinesSet", true), new XAttribute("headings", settings.PrintHeadings),
                new XAttribute("horizontalCentered", settings.CenterHorizontally), new XAttribute("verticalCentered", settings.CenterVertically));
        var margins = settings.Margins;
        yield return new XElement(S + "pageMargins", new XAttribute("left", margins.Left), new XAttribute("right", margins.Right),
            new XAttribute("top", margins.Top), new XAttribute("bottom", margins.Bottom),
            new XAttribute("header", margins.Header), new XAttribute("footer", margins.Footer));
        yield return new XElement(S + "pageSetup", new XAttribute("paperSize", WorksheetPaperCode(settings.Paper)),
            new XAttribute("orientation", settings.Orientation == WorksheetPageOrientation.Landscape ? "landscape" : "portrait"),
            chartSheet ? null : new object[] { new XAttribute("scale", settings.ScalePercent),
                new XAttribute("fitToWidth", settings.FitWidth), new XAttribute("fitToHeight", settings.FitHeight),
                new XAttribute("pageOrder", settings.PageOrder == WorksheetPageOrder.OverThenDown ? "overThenDown" : "downThenOver"),
                new XAttribute("draft", settings.Draft) },
            new XAttribute("blackAndWhite", settings.Monochrome),
            settings.FirstPageNumber is { } first ? new object[] { new XAttribute("useFirstPageNumber", true), new XAttribute("firstPageNumber", first) } : null);
    }

    private static IEnumerable<XElement> WriteWorksheetPrintNames(Worksheet sheet, int index)
    {
        if (sheet.PrintSettings is not { } settings) yield break;
        string qualifier = "'" + sheet.Name.Replace("'", "''", StringComparison.Ordinal) + "'!";
        if (!settings.PrintAreas.IsEmpty) yield return Name(PrintAreaName, PrintAreaFormula(qualifier, settings.PrintAreas));
        var titles = new List<string>(2);
        if (settings.RepeatRows is { } rows)
            titles.Add(FormattableString.Invariant($"{qualifier}${rows.First + 1}:${rows.Last + 1}"));
        if (settings.RepeatColumns is { } columns)
            titles.Add($"{qualifier}${CellAddress.ColumnLabel(columns.First)}:${CellAddress.ColumnLabel(columns.Last)}");
        if (titles.Count > 0) yield return Name(PrintTitlesName, string.Join(',', titles));

        XElement Name(string name, string formula) =>
            new(S + "definedName", new XAttribute("name", name), new XAttribute("localSheetId", index), formula);
    }

    private static string PrintAreaFormula(string qualifier, ImmutableArray<CellRange> areas) =>
        string.Join(',', areas.Select(range => qualifier + FilterRangeText(range, absolute: true)));

    private static void PatchWorkbookPrintAreas(PackageReader package, string workbookPart, XElement workbook, WorkbookDocument book,
        ImmutableHashSet<Guid> edited, WorkbookPackageLayout layout, Dictionary<string, XElement> parts)
    {
        var ns = workbook.Name.Namespace;
        var group = workbook.Element(ns + "definedNames");
        for (int index = 0; index < book.Sheets.Length; index++)
        {
            var sheet = book.Sheets[index];
            if (!edited.Contains(sheet.Id)) continue;
            package.CheckCancellation();
            var scoped = Items(group, "definedName").Where(name => Integer(Attr(name, "localSheetId"), -1) == index).ToArray();
            var original = scoped.SingleOrDefault(IsPrintArea);
            var areas = sheet.PrintSettings!.PrintAreas;
            if (!areas.IsEmpty)
            {
                string formula = PrintAreaFormula("'" + sheet.Name.Replace("'", "''", StringComparison.Ordinal) + "'!", areas);
                if (original is not null) original.Value = formula;
                else
                {
                    if (group is null)
                    {
                        group = new XElement(ns + "definedNames");
                        workbook.Elements().Last(element => element.Name.Namespace == ns &&
                            element.Name.LocalName is "sheets" or "functionGroups" or "externalReferences").AddAfterSelf(group);
                    }
                    group.Add(new XElement(ns + "definedName", new XAttribute("name", PrintAreaName), new XAttribute("localSheetId", index), formula));
                }
                continue;
            }

            original?.Remove();
            if (scoped.Any(name => string.Equals(Attr(name, "name"), PrintTitlesName, StringComparison.OrdinalIgnoreCase))) continue;
            var part = layout.Worksheets[sheet.Id].Part;
            var worksheet = parts.GetValueOrDefault(part) ?? package.Xml(part);
            if (sheet.PrintSettings.PageBands is not null || Child(Child(worksheet, "sheetPr"), "pageSetUpPr") is not null ||
                worksheet.Elements().Any(element => element.Name.Namespace == ns &&
                    element.Name.LocalName is "printOptions" or "pageMargins" or "pageSetup"))
                continue;
            // The area was the only source of the configured page layout. Keep its default settings when clearing the name.
            var setup = new XElement(ns + "pageSetup");
            var before = worksheet.Elements().LastOrDefault(element => element.Name.Namespace == ns &&
                element.Name.LocalName is "sheetData" or "sheetCalcPr" or "sheetProtection" or "protectedRanges" or
                    "scenarios" or "autoFilter" or "sortState" or "dataConsolidate" or "customSheetViews" or
                    "mergeCells" or "phoneticPr" or "conditionalFormatting" or "dataValidations" or "hyperlinks");
            if (before is null) throw new InvalidDataException("源工作表缺少打印设置的插入位置。");
            before.AddAfterSelf(setup);
            parts[part] = worksheet;
        }
        if (group is { HasElements: false } && !group.HasAttributes) group.Remove();
        parts[workbookPart] = workbook;
    }
}
