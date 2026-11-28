using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetCondition? ReadConditionalVisual(XElement rule, string type, WorkbookColors palette)
    {
        if (rule.Elements().FirstOrDefault() is not { } payload || payload.ElementsAfterSelf().Any() ||
            payload.Name != rule.Name.Namespace + type ||
            !HasOnlyAttributes(rule, "type", "priority", "dxfId", "stopIfTrue"))
            return null;
        var parts = payload.Elements().ToArray();
        var thresholdElements = parts.TakeWhile(part => part.Name == rule.Name.Namespace + "cfvo").ToArray();
        var stops = ImmutableArray.CreateBuilder<WorksheetConditionalThreshold>(thresholdElements.Length);
        foreach (var element in thresholdElements)
        {
            if (ReadThreshold(element) is not { } threshold) return null;
            stops.Add(threshold);
        }
        var thresholds = stops.MoveToImmutable();
        var colors = parts.Skip(thresholds.Length).ToArray();
        if (colors.Any(element => element.Name != rule.Name.Namespace + "color"))
            return null;

        if (type == "colorScale" && HasOnlyAttributes(payload) && (thresholds.Length is 2 or 3) && colors.Length == thresholds.Length)
        {
            var scale = ImmutableArray.CreateBuilder<WorksheetColorStop>(thresholds.Length);
            for (int index = 0; index < thresholds.Length; index++)
            {
                if (palette.Resolve(colors[index]) is not { } color) return null;
                scale.Add(new(thresholds[index], color));
            }
            return new ColorScaleCondition(scale.MoveToImmutable());
        }
        if (type == "dataBar" && thresholds.Length == 2 && colors.Length == 1 &&
            HasOnlyAttributes(payload, "minLength", "maxLength", "showValue") && palette.Resolve(colors[0]) is { } barColor)
            return new DataBarCondition(thresholds[0], thresholds[1], barColor,
                ReadLength("minLength", 10), ReadLength("maxLength", 90), IsEnabled(payload, "showValue"));
        if (type == "iconSet" && thresholds.Length == 3 && colors.Length == 0 &&
            HasOnlyAttributes(payload, "iconSet", "reverse", "showValue"))
        {
            var icons = ReadWorksheetIconSet(Attr(payload, "iconSet") ?? "3TrafficLights1");
            if (icons is { } set)
                return new IconSetCondition(set, thresholds, Flag(payload, "reverse"), IsEnabled(payload, "showValue"));
        }
        return null;

        int ReadLength(string attribute, int fallback) =>
            Attr(payload, attribute) is { } value ? Integer(value, -1) : fallback;
    }

    private static WorksheetIconSet? ReadWorksheetIconSet(string? token) => token switch
    {
        "3Arrows" => WorksheetIconSet.Arrows, "3TrafficLights1" => WorksheetIconSet.TrafficLights,
        "3Symbols" => WorksheetIconSet.Symbols, _ => null
    };

    private static string WorksheetIconSetToken(WorksheetIconSet set) => set switch
    {
        WorksheetIconSet.Arrows => "3Arrows", WorksheetIconSet.Symbols => "3Symbols", _ => "3TrafficLights1"
    };

    private static WorksheetConditionalThreshold? ReadThreshold(XElement element)
    {
        if (element.HasElements || !HasOnlyAttributes(element, "type", "val", "gte")) return null;
        WorksheetThresholdKind? kind = Attr(element, "type") switch
        {
            "min" => WorksheetThresholdKind.Minimum, "max" => WorksheetThresholdKind.Maximum,
            "num" => WorksheetThresholdKind.Number, "percent" => WorksheetThresholdKind.Percent,
            "percentile" => WorksheetThresholdKind.Percentile, _ => null
        };
        if (kind is WorksheetThresholdKind.Minimum or WorksheetThresholdKind.Maximum)
            return new(kind.Value, Inclusive: IsEnabled(element, "gte"));
        return kind is { } selected &&
            double.TryParse(Attr(element, "val"), NumberStyles.Float, CultureInfo.InvariantCulture, out double limit)
            ? new(selected, limit, IsEnabled(element, "gte")) : null;
    }

    private static void WriteConditionalVisual(XElement rule, WorksheetCondition condition)
    {
        XElement payload = condition switch
        {
            ColorScaleCondition scale => new(S + "colorScale",
                scale.Stops.Select(stop => WriteThreshold(stop.Threshold)), scale.Stops.Select(stop => WriteVisualColor(stop.Color))),
            DataBarCondition bar => new(S + "dataBar",
                bar.MinimumLength == 10 ? null : new XAttribute("minLength", bar.MinimumLength),
                bar.MaximumLength == 90 ? null : new XAttribute("maxLength", bar.MaximumLength),
                bar.ShowValue ? null : new XAttribute("showValue", 0),
                WriteThreshold(bar.Minimum), WriteThreshold(bar.Maximum), WriteVisualColor(bar.Color)),
            IconSetCondition icons => new(S + "iconSet",
                new XAttribute("iconSet", WorksheetIconSetToken(icons.Set)),
                icons.ShowValue ? null : new XAttribute("showValue", 0), icons.Reverse ? new XAttribute("reverse", 1) : null,
                icons.Thresholds.Select(WriteThreshold)),
            _ => throw new InvalidOperationException("未知条件图形。")
        };
        rule.SetAttributeValue("type", payload.Name.LocalName);
        rule.Add(payload);
    }

    private static XElement WriteThreshold(WorksheetConditionalThreshold threshold) => new(S + "cfvo",
        new XAttribute("type", threshold.Kind switch
        {
            WorksheetThresholdKind.Minimum => "min", WorksheetThresholdKind.Maximum => "max",
            WorksheetThresholdKind.Number => "num", WorksheetThresholdKind.Percent => "percent", _ => "percentile"
        }),
        threshold.Kind is WorksheetThresholdKind.Minimum or WorksheetThresholdKind.Maximum ? null :
            new XAttribute("val", threshold.Value.ToString("R", CultureInfo.InvariantCulture)),
        threshold.Inclusive ? null : new XAttribute("gte", 0));

    private static bool IsEnabled(XElement element, string name) => Attr(element, name) is not ("0" or "false");

    private static XElement WriteVisualColor(string rgb) => new(S + "color", new XAttribute("rgb", "FF" + rgb[1..]));
}
