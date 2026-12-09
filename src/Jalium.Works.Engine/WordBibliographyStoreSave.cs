using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal sealed record WordBibliographyStoreSave(TextCustomXmlItem? Before, TextCustomXmlItem After)
{
    internal static bool TryChanges(ImmutableArray<TextCustomXmlItem> before, ImmutableArray<TextCustomXmlItem> after,
        out WordBibliographyStoreSave? change)
    {
        change = null;
        if (before.SequenceEqual(after)) return true;
        if (before.Length == after.Length)
        {
            var edits = before.Zip(after).Where(pair => pair.First != pair.Second).Take(2).ToArray();
            if (edits is not [var edit] || edit.First.Id != edit.Second.Id || edit.First.PropertiesXml != edit.Second.PropertiesXml ||
                !IsLibrary(edit.First) || !IsLibrary(edit.Second)) return false;
            change = new(edit.First, edit.Second);
            return true;
        }
        if (after.Length != before.Length + 1 || !before.SequenceEqual(after[..^1]) || !IsLibrary(after[^1])) return false;
        change = new(null, after[^1]);
        return true;
    }

    private static bool IsLibrary(TextCustomXmlItem item) =>
        TextContentControls.ReadXml(item.Xml, TextContentControls.MaximumItemLength).Name == XName.Get("Sources", TextBibliography.Namespace);
}

internal static partial class OpenXmlFormat
{
    private static void PatchWordBibliographyStore(PackageReader package, string document, XNamespace documentNamespace,
        Dictionary<string, XElement> parts, WordBibliographyStoreSave edit)
    {
        var data = TextContentControls.ReadXml(edit.After.Xml, TextContentControls.MaximumItemLength);
        string[] native = [.. package.RelatedParts(document, "customXml").Where(part =>
            package.TryXml(part)?.Name == XName.Get("Sources", TextBibliography.Namespace))];
        if (edit.Before is { } previous)
        {
            var target = native.FirstOrDefault(part => package.Related(part, "customXmlProps") is { } properties &&
                package.TryXml(properties) is { } props && Guid.TryParse((string?)props.Attribute(CustomXmlProperties + "itemID"), out var id) &&
                id == previous.Id);
            if (target is null) throw new InvalidDataException("找不到原生文献来源部件。");
            parts[target] = data;
            return;
        }
        if (native.Length > 0) throw new InvalidDataException("原文件中已有无法安全替换的文献来源部件。");

        const string propertiesMime = "application/vnd.openxmlformats-officedocument.customXmlProperties+xml";
        string name = "itemWorksBibliography";
        for (int index = 1; package.ContainsPart($"customXml/{name}.xml") ||
            package.ContainsPart($"customXml/{name}Props.xml") || package.ContainsPart($"customXml/_rels/{name}.xml.rels"); index++)
            name = $"itemWorksBibliography{index}";
        string item = $"customXml/{name}.xml", propsPart = $"customXml/{name}Props.xml";
        string relationPart = WorksheetRelationshipPart(document);
        if (!parts.TryGetValue(relationPart, out var relations))
            parts.Add(relationPart, relations = package.TryXml(relationPart) ?? new XElement(Relations + "Relationships"));
        var occupied = relations.Elements(Relations + "Relationship").Select(edge => Attr(edge, "Id")).ToHashSet(StringComparer.Ordinal);
        string id = "rIdWorksBibliography";
        for (int index = 1; occupied.Contains(id); index++) id = "rIdWorksBibliography" + index.ToString(CultureInfo.InvariantCulture);
        string prefix = documentNamespace == W ? OfficeRelationship : StrictRelationship;
        relations.Add(new XElement(Relations + "Relationship", new XAttribute("Id", id),
            new XAttribute("Type", prefix + "customXml"), new XAttribute("Target", "/" + item)));
        var props = edit.After.PropertiesXml is { } original ? TextContentControls.ReadXml(original, 32_000) :
            new XElement(CustomXmlProperties + "datastoreItem");
        props.SetAttributeValue(CustomXmlProperties + "itemID", edit.After.Id.ToString("B").ToUpperInvariant());
        parts.Add(item, data);
        parts.Add(propsPart, props);
        parts.Add(WorksheetRelationshipPart(item), new XElement(Relations + "Relationships",
            new XElement(Relations + "Relationship", new XAttribute("Id", "rIdProps"),
                new XAttribute("Type", prefix + "customXmlProps"), new XAttribute("Target", name + "Props.xml"))));
        PackageXml(package, parts, "[Content_Types].xml").Add(
            new XElement(Types + "Override", new XAttribute("PartName", "/" + item), new XAttribute("ContentType", "application/xml")),
            new XElement(Types + "Override", new XAttribute("PartName", "/" + propsPart), new XAttribute("ContentType", propertiesMime)));
    }
}
