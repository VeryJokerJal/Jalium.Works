using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string WorksheetPaperExtensionUri = "urn:jalium:works:spreadsheet:print-paper:1";
    private static readonly XNamespace WorksheetPaperXml = WorksheetPaperExtensionUri;

    private static bool IsWorksheetPaperExtension(XElement element) => Attr(element, "uri") == WorksheetPaperExtensionUri;

    private static IEnumerable<XElement> WorksheetPaperExtensions(XElement sheet) =>
        sheet.Elements(sheet.Name.Namespace + "extLst").Elements(sheet.Name.Namespace + "ext").Where(IsWorksheetPaperExtension);

    private static bool ContainsOnlyWorksheetPaperExtension(XElement group) =>
        HasOnlyAttributes(group) && group.Elements().ToArray() is [var extension] &&
        extension.Name == group.Name.Namespace + "ext" && IsWorksheetPaperExtension(extension) && ReadPaperExtension(extension) is not null;

    private static WorksheetPaperDimensions? ReadPaperExtension(XElement extension)
    {
        if (extension.Elements().ToArray() is not [var paper] || paper.Name != WorksheetPaperXml + "paper" ||
            paper.HasElements || !HasOnlyAttributes(paper, "widthMm", "heightMm")) return null;
        return ReadDimensions(Attr(paper, "widthMm"), Attr(paper, "heightMm"), "mm");
    }

    private static WorksheetPaperDimensions? ReadWorksheetCustomPaper(PackageReader package, XElement sheet, XElement? setup,
        string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        string? width = Attr(setup, "paperWidth"), height = Attr(setup, "paperHeight");
        if (width is not null || height is not null)
        {
            if (ReadDimensions(width, height, Attr(setup, "paperUnits")) is { } native) return native;
            notices.Add(Loss("XLS-PRINT-PAPER-DIMENSIONS", part, "原有自定义纸张宽高缺失或无效，排版使用其余可读取的纸张信息。"));
        }

        var extensions = WorksheetPaperExtensions(sheet).Take(2).ToArray();
        if (extensions.Length != 0)
        {
            if (extensions is [var extension] && ReadPaperExtension(extension) is { } portable) return portable;
            notices.Add(Loss("XLS-PRINT-PAPER-EXTENSION", part, "自定义纸张扩展无效，排版使用其余可读取的纸张信息。"));
        }

        int code = Integer(Attr(setup, "paperSize"), -1);
        if (!WorksheetPrinterSettings.IsCustomPaperCode(code)) return null;
        if (RelationshipId(setup) is { } id && package.Related(part, "printerSettings", id) is { } printerPart)
        {
            try
            {
                byte[] bytes = package.ReadEmbeddedPart(printerPart, WorksheetPrinterSettings.MaximumDevModeBytes);
                if (WorksheetPrinterSettings.ReadCustomPaper(bytes) is { } printer) return printer;
            }
            catch (InvalidDataException) { }
        }
        notices.Add(Loss("XLS-PRINT-DEVICE-PAPER", part, "源打印设备的自定义尺寸无法读取。排版使用默认纸型，设备设置随原文件保留。"));
        return null;
    }

    private static WorksheetPaperDimensions? ReadDimensions(string? width, string? height, string? defaultUnit)
    {
        var result = new WorksheetPaperDimensions(Millimeters(width, defaultUnit), Millimeters(height, defaultUnit));
        return result.IsValid ? result : null;

        static double Millimeters(string? value, string? impliedUnit)
        {
            if (string.IsNullOrWhiteSpace(value)) return double.NaN;
            value = value.Trim();
            if (value.Length >= 3 && char.IsAsciiLetter(value[^1]) && char.IsAsciiLetter(value[^2]))
            {
                impliedUnit = value[^2..];
                value = value[..^2];
            }
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount)) return double.NaN;
            return impliedUnit switch
            {
                "mm" => amount, "cm" => amount * 10, "in" => amount * 25.4,
                "pt" => amount / WorksheetPaperDimensions.PointsPerMillimeter,
                "pi" or "pc" => amount * 12 / WorksheetPaperDimensions.PointsPerMillimeter,
                _ => double.NaN
            };
        }
    }

    private static string PaperMillimeters(double value) => value.ToString("0.#################", CultureInfo.InvariantCulture);

    private static XElement? WriteWorksheetPaperExtension(WorksheetPrintSettings? printing, XNamespace ns) =>
        printing?.CustomPaper is not { } size ? null : new XElement(ns + "ext",
            new XAttribute("uri", WorksheetPaperExtensionUri),
            new XElement(WorksheetPaperXml + "paper", new XAttribute("widthMm", PaperMillimeters(size.WidthMillimeters)),
                new XAttribute("heightMm", PaperMillimeters(size.HeightMillimeters))));

    private static int WorksheetPaperCode(WorksheetPaperSize paper) => paper switch
    {
        WorksheetPaperSize.Letter => 1, WorksheetPaperSize.Legal => 5, WorksheetPaperSize.A3 => 8, WorksheetPaperSize.A5 => 11, _ => 9
    };

    internal static CompatibilityNotice CustomWorksheetPaperNotice() => new("XLS-CUSTOM-PAPER-INTEROP", "自定义纸张",
        CompatibilityImpact.Limited, "工作簿保留自定义尺寸。Microsoft Excel 使用本机打印驱动支持的纸型，固定版式输出采用设置的尺寸。");

    private static bool CanPatchWorksheetPaper(XElement sheet)
    {
        var ns = sheet.Name.Namespace;
        var extensions = WorksheetPaperExtensions(sheet).Take(2).ToArray();
        return !sheet.Elements(ns + "pageSetup").Skip(1).Any() && !sheet.Elements(ns + "pageMargins").Skip(1).Any() &&
            !sheet.Elements(ns + "sheetPr").Skip(1).Any() &&
            !sheet.Elements(ns + "sheetPr").Elements(ns + "pageSetUpPr").Skip(1).Any() &&
            !sheet.Elements(ns + "extLst").Skip(1).Any() &&
            (extensions.Length == 0 || extensions is [var item] && ReadPaperExtension(item) is not null);
    }

    private static void PatchWorkbookPrintMedia(PackageReader package, WorkbookDocument book, WorkbookDocument previous,
        ImmutableHashSet<Guid> edited, WorkbookPackageLayout layout, Dictionary<string, XElement> parts)
    {
        for (int index = 0; index < book.Sheets.Length; index++)
        {
            var sheet = book.Sheets[index];
            if (!edited.Contains(sheet.Id)) continue;
            package.CheckCancellation();
            var prior = previous.Sheets[index].PrintSettings ?? new WorksheetPrintSettings();
            var settings = sheet.PrintSettings!;
            var native = PackageXml(package, parts, layout.Worksheets[sheet.Id].Part);
            var ns = native.Name.Namespace;

            bool paperChanged = settings.Paper != prior.Paper || settings.CustomPaper != prior.CustomPaper;
            if (paperChanged || settings.Orientation != prior.Orientation || settings.ScalePercent != prior.ScalePercent ||
                settings.FitWidth != prior.FitWidth || settings.FitHeight != prior.FitHeight)
            {
                var setup = GetOrAdd("pageSetup");
                if (paperChanged)
                {
                    setup.SetAttributeValue("paperSize", WorksheetPaperCode(settings.Paper));
                    setup.SetAttributeValue("usePrinterDefaults", null);
                    setup.SetAttributeValue("paperUnits", null);
                    var strictPaper = ns == S ? null : settings.CustomPaper;
                    setup.SetAttributeValue("paperWidth", strictPaper is { } size ? PaperMillimeters(size.WidthMillimeters) + "mm" : null);
                    setup.SetAttributeValue("paperHeight", strictPaper is { } dimensions ? PaperMillimeters(dimensions.HeightMillimeters) + "mm" : null);

                    WorksheetPaperExtensions(native).Remove();
                    if (ns == S && WriteWorksheetPaperExtension(settings, ns) is { } extension)
                        GetOrAdd("extLst").Add(extension);
                    else if (native.Element(ns + "extLst") is { HasElements: false } empty && HasOnlyAttributes(empty))
                        empty.Remove();
                }
                if (paperChanged || settings.Orientation != prior.Orientation)
                    setup.SetAttributeValue("orientation", settings.Orientation == WorksheetPageOrientation.Landscape ? "landscape" : "portrait");
                if (settings.ScalePercent != prior.ScalePercent) setup.SetAttributeValue("scale", settings.ScalePercent);
                if (settings.FitWidth != prior.FitWidth) setup.SetAttributeValue("fitToWidth", settings.FitWidth);
                if (settings.FitHeight != prior.FitHeight) setup.SetAttributeValue("fitToHeight", settings.FitHeight);
            }
            if (settings.FitToPages != prior.FitToPages)
            {
                var properties = GetOrAdd("sheetPr");
                var setupProperties = properties.Element(ns + "pageSetUpPr");
                if (setupProperties is null)
                {
                    setupProperties = new XElement(ns + "pageSetUpPr");
                    properties.Add(setupProperties);
                }
                setupProperties.SetAttributeValue("fitToPage", settings.FitToPages ? 1 : null);
            }
            if (settings.Margins != prior.Margins)
            {
                var margins = GetOrAdd("pageMargins");
                margins.SetAttributeValue("left", settings.Margins.Left);
                margins.SetAttributeValue("right", settings.Margins.Right);
                margins.SetAttributeValue("top", settings.Margins.Top);
                margins.SetAttributeValue("bottom", settings.Margins.Bottom);
                margins.SetAttributeValue("header", settings.Margins.Header);
                margins.SetAttributeValue("footer", settings.Margins.Footer);
            }

            XElement GetOrAdd(string name)
            {
                if (native.Element(ns + name) is { } element) return element;
                var added = new XElement(ns + name);
                InsertWorksheetStructureElement(native, added);
                return added;
            }
        }
    }
}
