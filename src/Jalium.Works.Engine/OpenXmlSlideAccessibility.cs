using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace SlideAccessibilityNamespace = "urn:jalium-works:slide-accessibility:1";
    private static readonly XNamespace DecorativeNamespace = "http://schemas.microsoft.com/office/drawing/2017/decorative";
    private const string ReadingOrderExtensionUri = "{ED4C1B9D-571C-4E52-9AE9-0C9F60C88CDD}";
    private const string DecorativeExtensionUri = "{C183D7F6-B498-43B3-948B-1728B52AA6E4}";
    private const string ObjectNameExtensionUri = "urn:jalium-works:slide-object-name:1";
    private static readonly XNamespace ObjectNameXml = ObjectNameExtensionUri;

    private static XElement? SlideNonVisualProperties(XElement element) =>
        Child(element.Elements().FirstOrDefault(item => item.Name.LocalName.StartsWith("nv", StringComparison.Ordinal)), "cNvPr");

    private static SlideObject ReadShapeAccessibility(XElement? properties, SlideObject shape)
    {
        string alt = Attr(properties, "descr") ?? Attr(properties, "title") ?? "";
        // Trim on a valid UTF-16 character boundary when foreign files exceed the model's text budget.
        if (alt.Length > 4096) alt = alt[..(char.IsHighSurrogate(alt[4095]) ? 4095 : 4096)];
        bool decorative = Items(Child(properties, "extLst"), "ext").Any(extension =>
            string.Equals(Attr(extension, "uri"), DecorativeExtensionUri, StringComparison.OrdinalIgnoreCase) &&
            Attr(extension.Element(DecorativeNamespace + "decorative"), "val") is "1" or "true");
        string? native = Attr(properties, "name");
        string? key = SlideObjectSelection.MorphKey(native);
        var marker = Items(Child(properties, "extLst"), "ext").FirstOrDefault(item => Attr(item, "uri") == ObjectNameExtensionUri)
            ?.Element(ObjectNameXml + "name");
        string? name = marker is not null && Attr(marker, "visible") == native ? Attr(marker, "model") :
            key is null ? native : null;
        if (name is { Length: > 255 }) name = name[..(char.IsHighSurrogate(name[254]) ? 254 : 255)];
        if (!SlideObjectTree.ValidName(name)) name = null;
        return shape with
        {
            AlternateText = alt, IsDecorative = decorative, MorphKey = key, Hidden = Attr(properties, "hidden") is "1" or "true",
            Name = shape.Group is null ? name : null,
            Group = shape.Group is { } group
                ? group with { Name = name ?? (key is not null ? "组合 " + (Attr(properties, "id") ?? "") : group.Name) }
                : null
        };
    }

    private static XElement WriteShapeAccessibility(XElement element, SlideObject item)
    {
        if (SlideNonVisualProperties(element) is not { } properties) return element;
        properties.SetAttributeValue("descr", item.AlternateText.Length == 0 ? null : item.AlternateText);
        WriteShapeName(properties, item);
        properties.SetAttributeValue("hidden", item.Hidden ? "1" : null);
        if (item.IsDecorative)
            SetShapeExtension(properties, DecorativeExtensionUri, new XElement(DecorativeNamespace + "decorative",
                new XAttribute(XNamespace.Xmlns + "adec", DecorativeNamespace), new XAttribute("val", "1")));
        return element;
    }

    private static void WriteShapeName(XElement properties, SlideObject item, bool replaceDefault = false)
    {
        string native = SlideObjectSelection.NativeName(item) ?? (replaceDefault
            ? $"{item.Kind} {Attr(properties, "id")}" : Attr(properties, "name") ?? item.Kind.ToString());
        properties.SetAttributeValue("name", native);
        string? model = SlideObjectSelection.ExplicitName(item);
        // Retain the logical name when a generated label or a Morph key occupies PowerPoint's name field.
        SetShapeExtension(properties, ObjectNameExtensionUri, native == model ? null :
            new XElement(ObjectNameXml + "name", new XAttribute("visible", native),
                model is null ? null : new XAttribute("model", model)));
    }

    private static void SetShapeExtension(XElement properties, string uri, XElement? payload)
    {
        var extensions = Child(properties, "extLst");
        var existing = Items(extensions, "ext").FirstOrDefault(item => Attr(item, "uri") == uri);
        if (payload is null)
        {
            if (existing is null) return;
            existing.Remove();
            if (!extensions!.HasElements) extensions.Remove();
            return;
        }
        if (existing is not null)
        {
            existing.ReplaceNodes(payload);
            return;
        }
        if (extensions is null)
        {
            XNamespace drawing = properties.Name.NamespaceName.StartsWith("http://purl.oclc.org/ooxml/", StringComparison.Ordinal)
                ? "http://purl.oclc.org/ooxml/drawingml/main" : A;
            extensions = new XElement(drawing + "extLst");
            properties.Add(extensions);
        }
        extensions.Add(new XElement(extensions.Name.Namespace + "ext", new XAttribute("uri", uri), payload));
    }

    private static ImmutableArray<Guid> ReadSlideReadingOrder(XElement slide, Dictionary<uint, Guid> nativeIds,
        string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var entries = slide.Element(P + "extLst")?.Elements(P + "ext")
            .Where(extension => Attr(extension, "uri") == ReadingOrderExtensionUri).ToArray();
        if (entries is not { Length: > 0 }) return [];
        var order = ImmutableArray.CreateBuilder<Guid>();
        var included = new HashSet<Guid>();
        bool limited = entries.Length != 1 || entries[0].Element(SlideAccessibilityNamespace + "readingOrder") is null;
        foreach (var reference in entries[0].Element(SlideAccessibilityNamespace + "readingOrder")?.Elements() ?? [])
        {
            if (reference.Name == SlideAccessibilityNamespace + "object" &&
                uint.TryParse(Attr(reference, "spid"), NumberStyles.None, CultureInfo.InvariantCulture, out uint key) &&
                nativeIds.TryGetValue(key, out Guid id) && included.Add(id))
                order.Add(id);
            else limited = true;
        }
        if (limited)
            notices.Add(Loss("PPT-READING-ORDER", part, "部分阅读顺序条目已失效或重复。其余对象按源顺序补齐。"));
        return order.ToImmutable();
    }

    private static XElement? WriteSlideReadingOrder(Slide slide)
    {
        if (slide.ReadingOrder.IsDefaultOrEmpty) return null;
        var nativeIds = SlideObjectTree.All(slide.Objects).Select((item, index) => (item.Id, Index: index + 2))
            .ToDictionary(item => item.Id, item => item.Index);
        var order = slide.ReadingOrder.Where(nativeIds.ContainsKey).Concat(slide.Objects.Select(item => item.Id)).Distinct();
        return new XElement(P + "ext", new XAttribute("uri", ReadingOrderExtensionUri),
            new XElement(SlideAccessibilityNamespace + "readingOrder",
                new XAttribute(XNamespace.Xmlns + "jwa", SlideAccessibilityNamespace),
                order.Select(id => new XElement(SlideAccessibilityNamespace + "object", new XAttribute("spid", nativeIds[id])))));
    }
}
