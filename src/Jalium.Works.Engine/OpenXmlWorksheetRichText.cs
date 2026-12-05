using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetRichText? ReadWorksheetRichText(XElement? contents, out bool limited)
    {
        limited = false;
        if (contents is null || !HasRichString(contents)) return null;
        var runs = ImmutableArray.CreateBuilder<WorksheetCharacterRun>();
        foreach (var element in contents.Elements())
        {
            if (element.Name == contents.Name.Namespace + "t")
            {
                runs.Add(new(DecodeSpreadsheetString(element.Value)));
                continue;
            }
            if (element.Name != contents.Name.Namespace + "r")
            {
                limited = true;
                continue;
            }
            if (runs.Count >= WorksheetRichText.MaximumRuns)
            {
                limited = true;
                return null;
            }
            var value = Child(element, "t");
            var properties = Child(element, "rPr");
            limited |= value is null || element.HasAttributes || element.Elements().Any(child => child != properties && child != value);
            var style = ReadWorksheetCharacterStyle(properties, out bool unsupported);
            limited |= unsupported;
            runs.Add(new(DecodeSpreadsheetString(value?.Value ?? ""), style));
        }
        var result = WorksheetRichText.Join(runs);
        return result.Runs.IsEmpty ? null : result;
    }

    private static WorksheetCharacterStyle? ReadWorksheetCharacterStyle(XElement? element, out bool limited)
    {
        limited = false;
        if (element is null) return null;
        bool unsupported = element.HasAttributes || element.Elements().GroupBy(child => child.Name).Any(group => group.Skip(1).Any()) ||
            element.Elements().Any(child => child.Name.Namespace != element.Name.Namespace || child.HasElements ||
                child.Name.LocalName is not ("rFont" or "sz" or "b" or "i" or "u" or "strike" or "vertAlign" or "color" or "scheme" or "family" or "charset"));
        string? family = Value("rFont"), rawSize = Value("sz");
        double size = Number(rawSize, double.NaN);
        var colorElement = Child(element, "color");
        var color = ReadWorksheetCellColor(colorElement);
        unsupported |= family is not null && !WorksheetThemeFontFamily.ValidFamily(family) ||
            rawSize is not null && size is not (>= 1 and <= 409) || colorElement is not null && color is null;
        var style = new WorksheetCharacterStyle(WorksheetThemeFontFamily.ValidFamily(family) ? family : null,
            size is >= 1 and <= 409 ? size : null, FlagValue("b"), FlagValue("i"),
            Child(element, "u") is null ? null : Parse("u", ReadUnderline, WorksheetUnderline.Single),
            FlagValue("strike"), Parse("vertAlign", ReadBaseline), color, Parse("scheme", ReadTheme),
            ByteValue("family"), ByteValue("charset"));
        limited = unsupported;
        return style == WorksheetCharacterStyle.Default ? null : style;

        string? Value(string name)
        {
            var child = Child(element, name);
            if (child is not null && !HasOnlyAttributes(child, "val")) unsupported = true;
            return Attr(child, "val");
        }

        bool? FlagValue(string name)
        {
            if (Child(element, name) is null) return null;
            string? value = Value(name);
            if (value is null or "1" or "true") return true;
            if (value is "0" or "false") return false;
            unsupported = true;
            return null;
        }

        int? ByteValue(string name)
        {
            if (Child(element, name) is null) return null;
            int value = Integer(Value(name), -1);
            if (value is >= 0 and <= 255) return value;
            unsupported = true;
            return null;
        }

        T? Parse<T>(string name, Func<string?, T?> parse, T? defaultValue = null) where T : struct
        {
            if (Child(element, name) is null) return null;
            string? value = Value(name);
            var parsed = value is null && defaultValue.HasValue ? defaultValue : parse(value);
            if (parsed is null) unsupported = true;
            return parsed;
        }
    }

    private static WorksheetUnderline? ReadUnderline(string? value) => value switch
    {
        "none" => WorksheetUnderline.None, "single" => WorksheetUnderline.Single, "double" => WorksheetUnderline.Double,
        "singleAccounting" => WorksheetUnderline.SingleAccounting, "doubleAccounting" => WorksheetUnderline.DoubleAccounting, _ => null
    };

    private static WorksheetFontBaseline? ReadBaseline(string? value) => value switch
    {
        "baseline" => WorksheetFontBaseline.Baseline, "superscript" => WorksheetFontBaseline.Superscript,
        "subscript" => WorksheetFontBaseline.Subscript, _ => null
    };

    private static WorksheetThemeFontRole? ReadTheme(string? value) => value switch
    {
        "none" => WorksheetThemeFontRole.None, "major" => WorksheetThemeFontRole.Major, "minor" => WorksheetThemeFontRole.Minor, _ => null
    };

    private static XElement WriteWorksheetInlineString(XNamespace ns, string text, WorksheetRichText? rich) => new(ns + "is",
        rich is null ? Literal(ns + "t", EncodeSpreadsheetString(text)) :
            rich.Runs.Select(run => new XElement(ns + "r", WriteWorksheetCharacterStyle(ns, run.Style), Literal(ns + "t", EncodeSpreadsheetString(run.Text)))));

    private static XElement? WriteWorksheetCharacterStyle(XNamespace ns, WorksheetCharacterStyle? style)
    {
        if (style is null || style == WorksheetCharacterStyle.Default) return null;
        var color = WriteWorksheetCellColor("color", style.Color);
        if (color is not null) color.Name = ns + "color";
        return new XElement(ns + "rPr", Element("rFont", style.FontFamily), Element("charset", style.CharacterSet),
            Element("family", style.FontFamilyClass), Element("b", Boolean(style.Bold)), Element("i", Boolean(style.Italic)),
            Element("strike", Boolean(style.StrikeThrough)), color, Element("sz", style.PointSize),
            Element("u", style.Underline switch
            {
                WorksheetUnderline.None => "none", WorksheetUnderline.Single => "single", WorksheetUnderline.Double => "double",
                WorksheetUnderline.SingleAccounting => "singleAccounting", WorksheetUnderline.DoubleAccounting => "doubleAccounting", _ => null
            }),
            Element("vertAlign", style.Baseline?.ToString().ToLowerInvariant()), Element("scheme", style.Theme?.ToString().ToLowerInvariant()));

        XElement? Element(string name, object? value) => value is null ? null : new XElement(ns + name, new XAttribute("val", value));
        static int? Boolean(bool? value) => value.HasValue ? value.Value ? 1 : 0 : null;
    }
}
