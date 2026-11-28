using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string DataBarRuleExtensionUri = "{B025F937-C7B1-47D3-B67F-A62EFF666E3E}";

    private static bool IsLinkedDataBar(XElement rule, out Guid id)
    {
        id = default;
        XNamespace ns = rule.Name.Namespace;
        return Attr(rule, "type") == "dataBar" && HasOnlyAttributes(rule, "type", "priority", "dxfId", "stopIfTrue") &&
            rule.Elements().Take(3).ToArray() is [var bar, var extensions] && bar.Name == ns + "dataBar" &&
            extensions.Name == ns + "extLst" && extensions.Elements().Take(2).ToArray() is [var extension] &&
            extension.Name == ns + "ext" && string.Equals(Attr(extension, "uri"), DataBarRuleExtensionUri, StringComparison.OrdinalIgnoreCase) &&
            extension.Elements().Take(2).ToArray() is [var marker] && marker.Name == SparklineXml + "id" &&
            !marker.HasElements && Guid.TryParse(marker.Value, out id) && id != Guid.Empty;
    }

    private static DataBarCondition? ReadExtendedDataBar(XElement rule, XElement? classic, WorkbookColors palette)
    {
        XNamespace ns = SparklineXml;
        if (rule.Name != ns + "cfRule" || Attr(rule, "type") != "dataBar" ||
            !HasOnlyAttributes(rule, "type", "id", "priority", "stopIfTrue") ||
            rule.Elements().Take(2).ToArray() is not [var bar] || bar.Name != ns + "dataBar" ||
            !HasOnlyAttributes(bar, "minLength", "maxLength", "showValue", "border", "gradient", "direction",
                "negativeBarColorSameAsPositive", "negativeBarBorderColorSameAsPositive", "axisPosition"))
            return null;
        var children = bar.Elements().Take(8).ToArray();
        if (children.Length is < 2 or > 7 || children[0].Name != ns + "cfvo" || children[1].Name != ns + "cfvo" ||
            ReadThreshold(children[0], extended: true) is not { } lower || ReadThreshold(children[1], extended: true) is not { } upper)
            return null;

        var colors = new Dictionary<XName, string>();
        foreach (var element in children.Skip(2))
        {
            if (element.Name.Namespace != ns || element.Name.LocalName is not
                ("fillColor" or "borderColor" or "negativeFillColor" or "negativeBorderColor" or "axisColor") ||
                palette.Resolve(element) is not { } rgb || !colors.TryAdd(element.Name, rgb)) return null;
        }
        string? positive = classic is null ? Color("fillColor") : palette.Resolve(Child(classic, "color"));
        if (positive is null || classic is not null && Color("fillColor") is not null) return null;
        WorksheetDataBarAxisPosition? axis = Attr(bar, "axisPosition") switch
        {
            null or "automatic" => WorksheetDataBarAxisPosition.Automatic, "middle" => WorksheetDataBarAxisPosition.Middle,
            "none" => WorksheetDataBarAxisPosition.None, _ => null
        };
        WorksheetDataBarDirection? direction = Attr(bar, "direction") switch
        {
            null or "context" => WorksheetDataBarDirection.Context, "leftToRight" => WorksheetDataBarDirection.LeftToRight,
            "rightToLeft" => WorksheetDataBarDirection.RightToLeft, _ => null
        };
        bool hasBorder = Flag(bar, "border");
        string? border = Color("borderColor");
        string? negative = Color("negativeFillColor");
        string? negativeBorder = Color("negativeBorderColor");
        string? axisColor = Color("axisColor");
        if (axis is null || direction is null || hasBorder != (border is not null) ||
            Flag(bar, "negativeBarColorSameAsPositive") == (negative is not null) ||
            (hasBorder && !IsEnabled(bar, "negativeBarBorderColorSameAsPositive")) != (negativeBorder is not null) ||
            (axis != WorksheetDataBarAxisPosition.None) != (axisColor is not null)) return null;
        bool showValue = (Attr(bar, "showValue") ?? Attr(classic, "showValue")) is not ("0" or "false");
        return new(lower, upper, positive, Integer(Attr(bar, "minLength"), 10), Integer(Attr(bar, "maxLength"), 90), showValue)
        {
            Options = new(IsEnabled(bar, "gradient"), direction.Value, axis.Value, negative, border, negativeBorder, axisColor ?? "#000000")
        };

        string? Color(string name) => colors.GetValueOrDefault(ns + name);
    }

    private static XElement WriteClassicDataBar(DataBarCondition bar)
    {
        bool standardFallback = bar.Options is not null && bar.MinimumLength == 0 && bar.MaximumLength == 100;
        return new XElement(S + "dataBar",
            standardFallback || bar.MinimumLength == 10 ? null : new XAttribute("minLength", bar.MinimumLength),
            standardFallback || bar.MaximumLength == 90 ? null : new XAttribute("maxLength", bar.MaximumLength),
            bar.ShowValue ? null : new XAttribute("showValue", 0),
            WriteThreshold(bar.Minimum), WriteThreshold(bar.Maximum), WriteVisualColor(bar.Color));
    }

    private static XElement WriteDataBarLink(Guid id) =>
        new(S + "extLst", new XElement(S + "ext", new XAttribute("uri", DataBarRuleExtensionUri),
            new XAttribute(XNamespace.Xmlns + "x14", SparklineXml), new XElement(SparklineXml + "id", ConditionalFormatIdentifier(id))));

    private static XElement WriteExtendedDataBar(Guid id, DataBarCondition bar, WorksheetDataBarOptions options)
    {
        XNamespace ns = SparklineXml;
        return new XElement(ns + "cfRule", new XAttribute("type", "dataBar"), new XAttribute("id", ConditionalFormatIdentifier(id)),
            new XElement(ns + "dataBar", new XAttribute("minLength", bar.MinimumLength), new XAttribute("maxLength", bar.MaximumLength),
                options.BorderColor is null ? null : new XAttribute("border", 1), options.Gradient ? null : new XAttribute("gradient", 0),
                options.Direction switch
                {
                    WorksheetDataBarDirection.LeftToRight => new XAttribute("direction", "leftToRight"),
                    WorksheetDataBarDirection.RightToLeft => new XAttribute("direction", "rightToLeft"),
                    _ => null
                },
                options.NegativeFillColor is null ? new XAttribute("negativeBarColorSameAsPositive", 1) : null,
                options.NegativeBorderColor is null ? null : new XAttribute("negativeBarBorderColorSameAsPositive", 0),
                options.AxisPosition switch
                {
                    WorksheetDataBarAxisPosition.Middle => new XAttribute("axisPosition", "middle"),
                    WorksheetDataBarAxisPosition.None => new XAttribute("axisPosition", "none"),
                    _ => null
                },
                WriteThreshold(bar.Minimum, extended: true), WriteThreshold(bar.Maximum, extended: true),
                Color("borderColor", options.BorderColor), Color("negativeFillColor", options.NegativeFillColor),
                Color("negativeBorderColor", options.NegativeBorderColor),
                options.AxisPosition == WorksheetDataBarAxisPosition.None ? null : Color("axisColor", options.AxisColor)));

        XElement? Color(string name, string? rgb) =>
            rgb is null ? null : new(ns + name, new XAttribute("rgb", "FF" + rgb[1..].ToUpperInvariant()));
    }
}
