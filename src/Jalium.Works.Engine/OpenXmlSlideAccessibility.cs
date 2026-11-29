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
        string? name = Attr(properties, "name");
        string? key = name is { Length: > 2 } && name.StartsWith("!!", StringComparison.Ordinal) && SlideMorphKeys.IsValid(name[2..]) ? name[2..] : null;
        return shape with { AlternateText = alt, IsDecorative = decorative, MorphKey = key };
    }

    private static XElement WriteShapeAccessibility(XElement element, SlideObject item)
    {
        if (SlideNonVisualProperties(element) is not { } properties) return element;
        properties.SetAttributeValue("descr", item.AlternateText.Length == 0 ? null : item.AlternateText);
        if (item.MorphKey is { } key) properties.SetAttributeValue("name", "!!" + key);
        if (item.IsDecorative)
            properties.Add(new XElement(A + "extLst",
                new XElement(A + "ext", new XAttribute("uri", DecorativeExtensionUri),
                    new XElement(DecorativeNamespace + "decorative",
                        new XAttribute(XNamespace.Xmlns + "adec", DecorativeNamespace), new XAttribute("val", "1")))));
        return element;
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
