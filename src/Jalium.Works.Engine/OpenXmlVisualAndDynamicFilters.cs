using System.Globalization;
using System.Xml.Linq;
using static Jalium.Works.Engine.WorksheetDynamicFilterKind;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly Dictionary<string, WorksheetDynamicFilterKind> DynamicFilterKinds =
        Enum.GetValues<WorksheetDynamicFilterKind>().ToDictionary(DynamicFilterToken, StringComparer.Ordinal);

    private static string DynamicFilterToken(WorksheetDynamicFilterKind kind)
    {
        if (kind is >= Quarter1 and <= Quarter4) return "Q" + (kind - Quarter1 + 1).ToString(CultureInfo.InvariantCulture);
        if (kind is >= January and <= December) return "M" + (kind - January + 1).ToString(CultureInfo.InvariantCulture);
        string name = kind.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private sealed class FilterImportContext(WorkbookColors colors, XElement? dxfs, WorkbookDateSystem dateSystem)
    {
        private readonly XElement[] _formats = Items(dxfs, "dxf").ToArray();
        public Dictionary<WorksheetDynamicFilter, WorksheetFilterBounds> DynamicBounds { get; } = new(ReferenceEqualityComparer.Instance);

        public WorksheetFilterCriteria? ReadColor(XElement node)
        {
            int index = Integer(Attr(node, "dxfId"), -1);
            if (!HasOnlyAttributes(node, "dxfId", "cellColor") ||
                Attr(node, "cellColor") is not (null or "0" or "1" or "false" or "true")) return null;
            return ReadDifferentialColor(index, Attr(node, "cellColor") is "0" or "false");
        }

        public WorksheetColorFilter? ReadDifferentialColor(int index, bool font)
        {
            if (index < 0 || index >= _formats.Length) return null;
            var format = _formats[index];
            var pattern = Child(Child(format, "fill"), "patternFill");
            string? type = Attr(pattern, "patternType");
            if (!font && type == "none") return new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, null);
            if (type is not (null or "solid")) return null;
            var color = (font ? Child(Child(format, "font"), "color") : null) ?? Child(pattern, "fgColor") ?? Child(pattern, "bgColor");
            if (font && WorkbookColors.IsAutomatic(color)) return new WorksheetColorFilter(WorksheetFilterVisualKind.FontColor, null);
            string? rgb = colors.Resolve(color);
            return rgb is null ? null : new WorksheetColorFilter(font ? WorksheetFilterVisualKind.FontColor : WorksheetFilterVisualKind.FillColor, rgb);
        }

        public WorksheetFilterCriteria? ReadDynamic(XElement node)
        {
            if (!HasOnlyAttributes(node, "type", "val", "maxVal", "valIso", "maxValIso") ||
                Attr(node, "type") is not { } type || !DynamicFilterKinds.TryGetValue(type, out var kind)) return null;
            var result = new WorksheetDynamicFilter(kind);
            double? minimum = CachedBoundary("val", "valIso");
            double? maximum = CachedBoundary("maxVal", "maxValIso");
            // Cached bounds identify which hidden rows came from the last native filter application.
            if (minimum is { } first && (kind is AboveAverage or BelowAverage ||
                kind < Quarter1 && maximum is { } last && last >= first))
                DynamicBounds.Add(result, new(first, maximum));
            return result;

            double? CachedBoundary(string numeric, string iso)
            {
                double number = Number(Attr(node, numeric), double.NaN);
                if (double.IsFinite(number)) return number;
                if (DateTime.TryParse(Attr(node, iso), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date))
                    return WorkbookCalendar.DateSerial(DateOnly.FromDateTime(date), dateSystem) + date.TimeOfDay.TotalDays;
                return null;
            }
        }
    }

    private static WorksheetIconFilter? ReadIconFilter(XElement node)
    {
        if (!HasOnlyAttributes(node, "iconSet", "iconId") || Attr(node, "iconSet") is not { } token) return null;
        string? index = Attr(node, "iconId");
        if (token == "NoIcons" && index is null or "0") return new(WorksheetIconSet.Arrows, null);
        if (WorksheetIconSets.Read(token) is not { } set || WorksheetIconSets.IsExtended(set) && node.Name.Namespace != SparklineXml)
            return null;
        return index is null ? new(set, null)
            : int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? new(set, id) : null;
    }

    private static XElement WriteIconFilter(WorksheetIconFilter icon)
    {
        bool extended = WorksheetIconSets.IsExtended(icon.Set);
        XNamespace ns = extended ? SparklineXml : S;
        var format = new XElement(ns + "iconFilter", new XAttribute("iconSet", WorksheetIconSets.Token(icon.Set)),
            icon.Index is { } id ? new XAttribute("iconId", id) : null);
        return extended ? WriteX14Choice(format, new XElement(S + "customFilters",
            new XElement(S + "customFilter", new XAttribute("val", "")),
            new XElement(S + "customFilter", new XAttribute("operator", "notEqual"), new XAttribute("val", " ")))) : format;
    }

    private static XElement WriteColorFilterDifferential(WorksheetColorFilter filter)
    {
        var (pattern, fg, bg) = filter switch
        {
            { Color: { } color } => ("solid", new XAttribute("rgb", "FF" + color[1..].ToUpperInvariant()), new XAttribute("rgb", "FFFFFFFF")),
            { Target: WorksheetFilterVisualKind.FontColor } => ("solid", new XAttribute("auto", 1), new XAttribute("indexed", 65)),
            _ => ("none", new XAttribute("indexed", 64), new XAttribute("indexed", 65))
        };
        return new XElement(S + "dxf", new XElement(S + "fill", new XElement(S + "patternFill",
            new XAttribute("patternType", pattern), new XElement(S + "fgColor", fg), new XElement(S + "bgColor", bg))));
    }
}
