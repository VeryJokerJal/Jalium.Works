using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    // Excel activates this extension only with the spelling it writes itself.
    private const string ConditionalFormatExtensionUri = "{78C0D931-6437-407d-A8EE-F0AAD7539E65}";

    private static bool IsConditionalFormatExtension(XElement element)
        => string.Equals(Attr(element, "uri"), ConditionalFormatExtensionUri, StringComparison.OrdinalIgnoreCase) &&
            element.Elements().Take(2).ToArray() is [var rules] && rules.Name == SparklineXml + "conditionalFormattings";

    private static bool IsExtendedIconRule(WorksheetCondition condition) => condition is IconSetCondition { NeedsExtendedXlsx: true };

    private static IconSetCondition? ReadExtendedIconRule(XElement item)
        => item.Name == SparklineXml + "cfRule" && Attr(item, "type") == "iconSet" &&
            HasOnlyAttributes(item, "type", "id", "priority", "stopIfTrue") &&
            item.Elements().Take(2).ToArray() is [var payload] && payload.Name == SparklineXml + "iconSet"
                ? ReadIconSet(payload, extended: true) : null;

    private static string ConditionalFormatIdentifier(Guid id) => id.ToString("B").ToUpperInvariant();

    private static XElement? WriteExtendedConditionalFormats(ImmutableArray<WorksheetConditionalFormat> rules)
    {
        var items = new XElement(SparklineXml + "conditionalFormattings");
        for (int index = 0; index < rules.Length; index++)
        {
            var rule = rules[index];
            var extended = rule.Condition switch
            {
                IconSetCondition { NeedsExtendedXlsx: true } icons =>
                    new XElement(SparklineXml + "cfRule", new XAttribute("type", "iconSet"), new XAttribute("priority", index + 1),
                        new XAttribute("id", ConditionalFormatIdentifier(rule.Id)),
                        rule.StopIfTrue ? new XAttribute("stopIfTrue", 1) : null, WriteIconSet(icons, extended: true)),
                DataBarCondition { Options: { } options } bars => WriteExtendedDataBar(rule.Id, bars, options),
                _ => null
            };
            if (extended is not null)
                items.Add(new XElement(SparklineXml + "conditionalFormatting", new XAttribute(XNamespace.Xmlns + "xm", SpreadsheetFormulaXml),
                    extended, new XElement(SpreadsheetFormulaXml + "sqref", string.Join(' ', rule.Areas))));
        }
        return items.HasElements ? new XElement(S + "ext", new XAttribute("uri", ConditionalFormatExtensionUri),
            new XAttribute(XNamespace.Xmlns + "x14", SparklineXml), items) : null;
    }

    private static XElement? ReadX14Choice(XElement alternate, string name)
    {
        if (alternate.Name != MarkupCompatibility + "AlternateContent") return null;
        foreach (var choice in alternate.Elements(MarkupCompatibility + "Choice"))
        {
            string? prefix = Attr(choice, "Requires");
            if (!string.IsNullOrWhiteSpace(prefix) && prefix.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.') &&
                choice.GetNamespaceOfPrefix(prefix) == SparklineXml &&
                choice.Elements().Take(2).ToArray() is [var extended] && extended.Name == SparklineXml + name)
                return extended;
        }
        return null;
    }

    private static XElement WriteX14Choice(XElement choice, XElement? fallback = null) => new(MarkupCompatibility + "AlternateContent",
        new XAttribute(XNamespace.Xmlns + "mc", MarkupCompatibility), new XAttribute(XNamespace.Xmlns + "x14", SparklineXml),
        new XElement(MarkupCompatibility + "Choice", new XAttribute("Requires", "x14"), choice),
        fallback is null ? null : new XElement(MarkupCompatibility + "Fallback", fallback));
}
