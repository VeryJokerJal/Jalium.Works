using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string PivotValueDisplayExtension = "{E15A36E0-9728-4e99-A89B-3F7291B0FE68}";

    private static bool UsesPivotValueExtension(WorkbookPivotMeasure measure) => measure.ValueDisplay is
        WorkbookPivotValueDisplay.PercentOfParentRowTotal or WorkbookPivotValueDisplay.PercentOfParentColumnTotal or
        WorkbookPivotValueDisplay.PercentOfParentTotal;

    private static WorkbookPivotMeasure? ReadPivotValueOptions(XElement field, WorkbookPivotMeasure measure,
        IReadOnlyDictionary<int, string> customFormats)
    {
        WorkbookPivotValueDisplay? display = Attr(field, "showDataAs") switch
        {
            null or "normal" => WorkbookPivotValueDisplay.Normal,
            "percentOfTotal" => WorkbookPivotValueDisplay.PercentOfGrandTotal,
            "percentOfRow" => WorkbookPivotValueDisplay.PercentOfRowTotal,
            "percentOfCol" => WorkbookPivotValueDisplay.PercentOfColumnTotal,
            _ => null
        };
        if (field.HasElements)
        {
            if (display != WorkbookPivotValueDisplay.Normal || field.Elements().Count() != 1 ||
                field.Element(S + "extLst") is not { } extensions || extensions.Elements().Count() != 1 ||
                extensions.Element(S + "ext") is not { } extension || Attr(extension, "uri") != PivotValueDisplayExtension ||
                !ValidExtensionLeaf(extension, PivotLabels2010 + "dataField", "pivotShowAs"))
                return null;
            display = Attr(extension.Element(PivotLabels2010 + "dataField"), "pivotShowAs") switch
            {
                "percentOfParentRow" => WorkbookPivotValueDisplay.PercentOfParentRowTotal,
                "percentOfParentCol" => WorkbookPivotValueDisplay.PercentOfParentColumnTotal,
                "percentOfParent" => WorkbookPivotValueDisplay.PercentOfParentTotal,
                _ => null
            };
        }
        if (display is null) return null;
        var result = measure with
        {
            ValueDisplay = display.Value,
            BaseField = display == WorkbookPivotValueDisplay.PercentOfParentTotal ? Integer(Attr(field, "baseField"), -1) : null
        };
        if (Attr(field, "numFmtId") is not { } raw) return result;
        int format = Integer(raw, -1);
        if (customFormats.TryGetValue(format, out string? code)) return result with { NumberFormatCode = code };
        bool percent = display != WorkbookPivotValueDisplay.Normal;
        return format switch
        {
            0 when percent => result with { NumberFormatCode = "General" },
            0 => result,
            10 when percent => result,
            > 0 and < 164 => result with { BuiltInNumberFormatId = format },
            _ => null
        };
    }

    private static object[] WritePivotValueOptions(WorkbookPivotMeasure measure, Dictionary<string, int> numberFormats)
    {
        var settings = new List<object>();
        var standard = measure.ValueDisplay switch
        {
            WorkbookPivotValueDisplay.PercentOfGrandTotal => "percentOfTotal",
            WorkbookPivotValueDisplay.PercentOfRowTotal => "percentOfRow",
            WorkbookPivotValueDisplay.PercentOfColumnTotal => "percentOfCol",
            _ => null
        };
        if (standard is not null) settings.Add(new XAttribute("showDataAs", standard));
        if (measure.ValueDisplay != WorkbookPivotValueDisplay.Normal)
        {
            settings.Add(new XAttribute("baseField", measure.BaseField ?? 0));
            settings.Add(new XAttribute("baseItem", 0));
        }
        if (measure.HasValueNumberFormat)
            settings.Add(new XAttribute("numFmtId", StyleNumberFormatId(measure.ValueNumberStyle(), numberFormats)));
        var extension = measure.ValueDisplay switch
        {
            WorkbookPivotValueDisplay.PercentOfParentRowTotal => "percentOfParentRow",
            WorkbookPivotValueDisplay.PercentOfParentColumnTotal => "percentOfParentCol",
            WorkbookPivotValueDisplay.PercentOfParentTotal => "percentOfParent",
            _ => null
        };
        if (extension is not null)
            settings.Add(new XElement(S + "extLst", new XElement(S + "ext", new XAttribute("uri", PivotValueDisplayExtension),
                new XAttribute(XNamespace.Xmlns + "x14", PivotLabels2010),
                new XElement(PivotLabels2010 + "dataField", new XAttribute("pivotShowAs", extension)))));
        return settings.ToArray();
    }
}
