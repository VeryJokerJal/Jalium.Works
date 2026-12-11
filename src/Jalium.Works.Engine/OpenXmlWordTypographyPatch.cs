using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static bool CanPatchWordParagraphTypography(XElement paragraph)
    {
        var ns = paragraph.Name.Namespace;
        if (paragraph.Elements().Where(element => element.Name.LocalName == "AlternateContent")
            .Any(element => element.Descendants().Any(child => child.Name.LocalName == "pPr")))
            return false;
        var properties = paragraph.Elements().Where(element => element.Name.LocalName == "pPr").Take(2).ToArray();
        if (properties.Length == 0) return true;
        if (properties.Length != 1 || properties[0].Name != ns + "pPr" || properties[0] != paragraph.Elements().First() ||
            HasAlternateWordOptions(properties[0]))
            return false;
        int seen = 0;
        foreach (var flag in properties[0].Descendants())
        {
            int field = flag.Name.LocalName switch { "kinsoku" => 1, "autoSpaceDE" => 2, "autoSpaceDN" => 4, _ => 0 };
            if (field == 0) continue;
            if ((seen & field) != 0 || flag.Parent != properties[0] || flag.Name.Namespace != ns || !IsPlainWordOption(flag) ||
                flag.Attribute(ns + "val")?.Value is not (null or "0" or "1" or "false" or "true" or "off" or "on"))
                return false;
            seen |= field;
        }
        return true;
    }

    private static void PatchWordParagraphTypography(XElement paragraph, WordParagraphTypographyChange change)
    {
        if (!CanPatchWordParagraphTypography(paragraph)) throw InvalidParagraph();
        var ns = paragraph.Name.Namespace;
        var properties = paragraph.Element(ns + "pPr");
        SetFlag("kinsoku", change.Before?.UseKinsoku, change.After?.UseKinsoku);
        SetFlag("autoSpaceDE", change.Before?.SpaceLatin, change.After?.SpaceLatin);
        SetFlag("autoSpaceDN", change.Before?.SpaceDigits, change.After?.SpaceDigits);

        void SetFlag(string name, bool? before, bool? after)
        {
            if (before == after) return;
            var existing = properties?.Element(ns + name);
            if ((existing is null ? (bool?)null : PageFlag(existing)) != before) throw InvalidParagraph();
            if (after is null)
            {
                existing?.Remove();
                return;
            }
            if (existing is not null)
            {
                existing.SetAttributeValue(ns + "val", after.Value ? "1" : "0");
                return;
            }
            if (properties is null)
            {
                properties = new XElement(ns + "pPr");
                paragraph.AddFirst(properties);
            }
            var replacement = new XElement(ns + name, new XAttribute(ns + "val", after.Value ? "1" : "0"));
            // Preserve the CT_PPrBase order among native siblings without moving any extension nodes.
            var previous = properties.Elements().LastOrDefault(element => element.Name.Namespace == ns &&
                ParagraphPropertyPrecedesTypography(element.Name.LocalName, name));
            if (previous is null) properties.AddFirst(replacement);
            else previous.AddAfterSelf(replacement);
        }
    }

    private static bool ParagraphPropertyPrecedesTypography(string property, string target) =>
        property is "pStyle" or "keepNext" or "keepLines" or "pageBreakBefore" or "framePr" or "widowControl" or "numPr" or
            "suppressLineNumbers" or "pBdr" or "shd" or "tabs" or "suppressAutoHyphens" ||
        target != "kinsoku" && property is ("kinsoku" or "wordWrap" or "overflowPunct" or "topLinePunct") ||
        target == "autoSpaceDN" && property == "autoSpaceDE";

    private static bool IsPlainWordOption(XElement element) =>
        element.Nodes().All(node => node is XText text && string.IsNullOrWhiteSpace(text.Value)) &&
        element.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name == element.Name.Namespace + "val");

    private static bool HasAlternateWordOptions(XElement parent) =>
        parent.Elements().Where(element => element.Name.LocalName == "AlternateContent")
            .Any(element => element.Descendants().Any(child => child.Name.Namespace == parent.Name.Namespace));

    private static bool CanPatchWordPunctuationCompression(XElement? settings, XNamespace ns)
    {
        if (settings is null) return true;
        if (HasAlternateWordOptions(settings)) return false;
        return settings.Descendants().Where(element => element.Name.LocalName == "characterSpacingControl").Take(2).ToArray() switch
        {
            [] => true,
            [var option] => option.Parent == settings && option.Name == ns + "characterSpacingControl" && IsPlainWordOption(option) &&
                ReadWordPunctuationCompressionValue(option.Attribute(ns + "val")?.Value) is not null,
            _ => false
        };
    }

    private static void PatchWordPunctuationCompression(XElement settings, TextPunctuationCompression? compression)
    {
        var ns = settings.Name.Namespace;
        if (!CanPatchWordPunctuationCompression(settings, ns))
            throw new InvalidDataException("无法安全更新原生 Word 标点压缩设置。");
        var existing = settings.Element(ns + "characterSpacingControl");
        if (compression is null)
        {
            existing?.Remove();
            return;
        }
        var value = WordPunctuationCompressionAttribute(ns, compression.Value);
        if (existing is not null)
        {
            existing.SetAttributeValue(value.Name, value.Value);
            return;
        }
        var replacement = new XElement(ns + "characterSpacingControl", value);
        // CT_Settings orders this setting after noPunctuationKerning and before printTwoOnOne.
        var previous = settings.Elements().LastOrDefault(element => element.Name.Namespace == ns &&
            PrecedesPunctuationCompression(element.Name.LocalName));
        if (previous is null) settings.AddFirst(replacement);
        else previous.AddAfterSelf(replacement);
    }

    private static bool PrecedesPunctuationCompression(string name) => PrecedesTracking(name) || name is
        "trackRevisions" or "doNotTrackMoves" or "doNotTrackFormatting" or "documentProtection" or "autoFormatOverride" or
        "styleLockTheme" or "styleLockQFSet" or "defaultTabStop" or "autoHyphenation" or "consecutiveHyphenLimit" or
        "hyphenationZone" or "doNotHyphenateCaps" or "showEnvelope" or "summaryLength" or "clickAndTypeStyle" or
        "defaultTableStyle" or "evenAndOddHeaders" or "bookFoldRevPrinting" or "bookFoldPrinting" or "bookFoldPrintingSheets" or
        "drawingGridHorizontalSpacing" or "drawingGridVerticalSpacing" or "displayHorizontalDrawingGridEvery" or
        "displayVerticalDrawingGridEvery" or "doNotUseMarginsForDrawingGridOrigin" or "drawingGridHorizontalOrigin" or
        "drawingGridVerticalOrigin" or "doNotShadeFormData" or "noPunctuationKerning";

    private static XAttribute WordPunctuationCompressionAttribute(XNamespace ns, TextPunctuationCompression compression) =>
        new(ns + "val", compression switch
        {
            TextPunctuationCompression.None => "doNotCompress",
            TextPunctuationCompression.PunctuationAndKana => "compressPunctuationAndJapaneseKana",
            _ => "compressPunctuation"
        });
}
