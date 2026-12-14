using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string SectionListExtensionUri = "{521415D9-36F7-43E2-AB2F-B90AF26B5E84}";
    private static readonly XNamespace SectionNamespace = "http://schemas.microsoft.com/office/powerpoint/2010/main";

    private static ImmutableArray<PresentationSection> ReadPresentationSections(PackageReader package, string part, XElement main,
        IReadOnlyDictionary<uint, Guid> nativeSlideIds, Guid[] slideOrder,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var extensions = Items(Child(main, "extLst"), "ext").Where(item =>
            string.Equals(Attr(item, "uri"), SectionListExtensionUri, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (extensions.Length == 0) return [];
        int nativeSlideCount = slideOrder.Length;
        try
        {
            if (extensions.Length != 1 || extensions[0].Element(SectionNamespace + "sectionLst") is not { } list ||
                nativeSlideIds.Count != nativeSlideCount)
                throw new InvalidDataException("演示文稿的节扩展或原生幻灯片标识无效。");
            var sections = ImmutableArray.CreateBuilder<PresentationSection>();
            bool hasAdditionalProperties = false;
            int remaining = nativeSlideCount;
            foreach (var element in list.Elements(SectionNamespace + "section"))
            {
                if (sections.Count == PresentationSections.MaximumSections ||
                    element.Element(SectionNamespace + "sldIdLst") is not { } members)
                    throw new InvalidDataException("节的数量或幻灯片列表无效。");
                var ids = ImmutableArray.CreateBuilder<Guid>();
                foreach (var member in members.Elements(SectionNamespace + "sldId"))
                {
                    if (remaining-- <= 0 || !TryPresentationSlideId(member, out uint key) || !nativeSlideIds.TryGetValue(key, out Guid id))
                        throw new InvalidDataException("节引用了无法识别的幻灯片。");
                    ids.Add(id);
                }
                string? identifier = Attr(element, "id");
                Guid sectionId = identifier is null ? package.Identity($"section:{sections.Count}") :
                    Guid.TryParse(identifier, out Guid parsed) ? parsed : Guid.Empty;
                hasAdditionalProperties |= element.Elements().Any(child => child != members);
                sections.Add(new(sectionId, Attr(element, "name") ?? "", ids.ToImmutable()));
            }
            if (sections.Count == 0) throw new InvalidDataException("节列表为空。");
            if (nativeSlideCount == 0)
                sections[0] = sections[0] with { SlideIds = [package.Identity("slide:0")] };
            var result = sections.ToImmutable();
            var order = nativeSlideCount == 0 ? [package.Identity("slide:0")] : slideOrder;
            PresentationSections.Validate(result, [.. order.Select(id => new Slide(id, null, []))]);
            if (hasAdditionalProperties)
                notices.Add(Loss("PPT-SECTION-EXTENSIONS", part, "节的其他扩展属性仅随原件保留。"));
            return result;
        }
        catch (InvalidDataException error)
        {
            notices.Add(Loss("PPT-SECTION-LIST", part, error.Message));
            return [];
        }
    }

    private static bool TryPresentationSlideId(XElement element, out uint id)
        => uint.TryParse(element.Attribute("id")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out id);

    private static int NativePresentationSlideId(int number) => 255 + number;

    private static XElement? WritePresentationSections(ImmutableArray<PresentationSection> sections, IReadOnlyDictionary<Guid, int> slideNumbers)
    {
        if (sections.IsEmpty) return null;
        var list = new XElement(SectionNamespace + "sectionLst", new XAttribute(XNamespace.Xmlns + "p14", SectionNamespace),
            sections.Select(section => WritePresentationSection(section, id => (uint)NativePresentationSlideId(slideNumbers[id]))));
        return new XElement(P + "extLst", new XElement(P + "ext", new XAttribute("uri", SectionListExtensionUri), list));
    }

    private static XElement WritePresentationSection(PresentationSection section, Func<Guid, uint> number) =>
        new(SectionNamespace + "section", new XAttribute("name", section.Name), new XAttribute("id", ZoomGuid(section.Id)),
            new XElement(SectionNamespace + "sldIdLst", section.SlideIds.Select(id =>
                new XElement(SectionNamespace + "sldId", new XAttribute("id", number(id))))));
}
