using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetCondition? ReadConditionalVisual(XElement rule, string type, WorkbookColors palette, bool linkedDataBar = false)
    {
        if (rule.Elements().FirstOrDefault() is not { } payload || !linkedDataBar && payload.ElementsAfterSelf().Any() ||
            payload.Name != rule.Name.Namespace + type ||
            !HasOnlyAttributes(rule, "type", "priority", "dxfId", "stopIfTrue"))
            return null;
        if (type == "iconSet") return ReadIconSet(payload, extended: false);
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
        return null;

        int ReadLength(string attribute, int fallback) =>
            Attr(payload, attribute) is { } value ? Integer(value, -1) : fallback;
    }

    private static IconSetCondition? ReadIconSet(XElement payload, bool extended)
    {
        if (!HasOnlyAttributes(payload, "iconSet", "reverse", "showValue", "percent", "custom") ||
            WorksheetIconSets.Read(Attr(payload, "iconSet") ?? "3TrafficLights1") is not { } set)
            return null;
        bool custom = Flag(payload, "custom");
        if (!extended && (custom || WorksheetIconSets.IsExtended(set))) return null;
        int count = WorksheetIconSets.LevelCount(set);
        var parts = payload.Elements().Take(count * 2 + 1).ToArray();
        if (parts.Length != (custom ? count * 2 : count)) return null;
        var thresholds = ImmutableArray.CreateBuilder<WorksheetConditionalThreshold>(count);
        var icons = ImmutableArray.CreateBuilder<WorksheetIconReference?>(custom ? count : 0);
        for (int band = 0; band < count; band++)
        {
            var item = parts[band];
            if (item.Name != payload.Name.Namespace + "cfvo" || ReadThreshold(item, extended) is not { } threshold) return null;
            thresholds.Add(threshold);
            if (!custom) continue;
            var assignment = parts[count + band];
            if (assignment.Name != payload.Name.Namespace + "cfIcon" || assignment.HasElements ||
                !HasOnlyAttributes(assignment, "iconSet", "iconId") || Attr(assignment, "iconSet") is not { } token)
                return null;
            int index = Integer(Attr(assignment, "iconId"), -1);
            if (token == "NoIcons" && index == 0) icons.Add(null);
            else if (WorksheetIconSets.Read(token) is { } named && WorksheetIconSets.Contains(new(named, index))) icons.Add(new WorksheetIconReference(named, index));
            else return null;
        }
        return new IconSetCondition(set, thresholds.MoveToImmutable(), Flag(payload, "reverse"), IsEnabled(payload, "showValue"))
        {
            CustomIcons = icons.MoveToImmutable()
        };
    }

    private static WorksheetConditionalThreshold? ReadThreshold(XElement element, bool extended = false)
    {
        string? value = Attr(element, "val");
        if (!HasOnlyAttributes(element, "type", "val", "gte")) return null;
        if (extended)
        {
            var children = element.Elements().Take(2).ToArray();
            if (children is [var formula] && formula.Name == SpreadsheetFormulaXml + "f" && !formula.HasElements) value = formula.Value;
            else if (children.Length != 0) return null;
        }
        else if (element.HasElements) return null;
        WorksheetThresholdKind? kind = Attr(element, "type") switch
        {
            "min" => WorksheetThresholdKind.Minimum, "max" => WorksheetThresholdKind.Maximum,
            "autoMin" when extended => WorksheetThresholdKind.AutomaticMinimum,
            "autoMax" when extended => WorksheetThresholdKind.AutomaticMaximum,
            "num" => WorksheetThresholdKind.Number, "percent" => WorksheetThresholdKind.Percent,
            "percentile" => WorksheetThresholdKind.Percentile, "formula" => WorksheetThresholdKind.Formula, _ => null
        };
        if (kind is WorksheetThresholdKind.Minimum or WorksheetThresholdKind.Maximum or
            WorksheetThresholdKind.AutomaticMinimum or WorksheetThresholdKind.AutomaticMaximum)
            return new(kind.Value, Inclusive: IsEnabled(element, "gte"));
        if (kind == WorksheetThresholdKind.Formula && !string.IsNullOrEmpty(value))
            return new WorksheetConditionalThreshold(kind.Value, Inclusive: IsEnabled(element, "gte"))
                { Formula = "=" + WorkbookReferences.FutureFunctions(value.TrimStart('='), toOpenXml: false) };
        return kind is { } selected &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double limit)
            ? new(selected, limit, IsEnabled(element, "gte")) : null;
    }

    private static void WriteConditionalVisual(XElement rule, WorksheetCondition condition)
    {
        XElement payload = condition switch
        {
            ColorScaleCondition scale => new(S + "colorScale",
                scale.Stops.Select(stop => WriteThreshold(stop.Threshold)), scale.Stops.Select(stop => WriteVisualColor(stop.Color))),
            DataBarCondition bar => WriteClassicDataBar(bar),
            IconSetCondition icons => WriteIconSet(icons, extended: false),
            _ => throw new InvalidOperationException("未知条件图形。")
        };
        rule.SetAttributeValue("type", payload.Name.LocalName);
        rule.Add(payload);
    }

    private static XElement WriteIconSet(IconSetCondition icons, bool extended)
    {
        XNamespace ns = extended ? SparklineXml : S;
        return new XElement(ns + "iconSet", new XAttribute("iconSet", WorksheetIconSets.Token(icons.Set)),
            icons.ShowValue ? null : new XAttribute("showValue", 0), icons.Reverse ? new XAttribute("reverse", 1) : null,
            icons.CustomIcons.IsEmpty ? null : new XAttribute("custom", 1),
            icons.Thresholds.Select(threshold => WriteThreshold(threshold.Kind switch
            {
                WorksheetThresholdKind.Minimum => threshold with { Kind = WorksheetThresholdKind.Percent, Value = 0 },
                WorksheetThresholdKind.Maximum => threshold with { Kind = WorksheetThresholdKind.Percent, Value = 100 },
                _ => threshold
            }, extended)),
            icons.CustomIcons.Select(icon => new XElement(ns + "cfIcon",
                new XAttribute("iconSet", icon is { } value ? WorksheetIconSets.Token(value.Set) : "NoIcons"),
                new XAttribute("iconId", icon?.Index ?? 0))));
    }

    private static XElement WriteThreshold(WorksheetConditionalThreshold threshold, bool extended = false)
    {
        XNamespace ns = extended ? SparklineXml : S;
        string? value = threshold.Kind switch
        {
            WorksheetThresholdKind.Minimum or WorksheetThresholdKind.Maximum or
                WorksheetThresholdKind.AutomaticMinimum or WorksheetThresholdKind.AutomaticMaximum => null,
            WorksheetThresholdKind.Formula => WorkbookReferences.FutureFunctions(threshold.Formula![1..], toOpenXml: true),
            _ => threshold.Value.ToString("R", CultureInfo.InvariantCulture)
        };
        return new XElement(ns + "cfvo", new XAttribute("type", threshold.Kind switch
        {
            WorksheetThresholdKind.Minimum => "min", WorksheetThresholdKind.Maximum => "max",
            WorksheetThresholdKind.AutomaticMinimum => extended ? "autoMin" : "min",
            WorksheetThresholdKind.AutomaticMaximum => extended ? "autoMax" : "max",
            WorksheetThresholdKind.Number => "num", WorksheetThresholdKind.Percent => "percent",
            WorksheetThresholdKind.Formula => "formula", _ => "percentile"
        }),
        !extended && value is not null ? new XAttribute("val", value) : null, threshold.Inclusive ? null : new XAttribute("gte", 0),
        extended && value is not null ? new XElement(SpreadsheetFormulaXml + "f", value) : null);
    }

    private static bool IsEnabled(XElement element, string name) => Attr(element, name) is not ("0" or "false");

    private static XElement WriteVisualColor(string rgb) => new(S + "color", new XAttribute("rgb", "FF" + rgb[1..]));
}
