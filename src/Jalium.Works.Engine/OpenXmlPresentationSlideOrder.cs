using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class PresentationSlideOrderInspector(PackageReader package, string mainPart)
    {
        private readonly HashSet<string> _inspected = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<PresentationNumberedLinkSource> _numberedLinks = [];
        private readonly HashSet<PresentationSectionZoomSource> _sectionZooms = [];
        private readonly HashSet<(string Part, uint NativeId)> _slideZooms = [];

        internal void Inspect(string? part, XElement? root, Guid? slideId = null)
        {
            if (part is null || root is null || !_inspected.Add(part)) return;
            foreach (var element in root.Descendants())
            {
                if (TryNumberedSlideAction(element, out _, out int index))
                    _numberedLinks.Add(new(part, index, IsRemovablePresentationLink(element)));
                if ((element.Name == SectionZoomNamespace + "sectionZmObj" || element.Name == SummaryZoomNamespace + "summaryZmObj") &&
                    Guid.TryParse(element.Attribute("sectionId")?.Value, out Guid section)) _sectionZooms.Add(new(part, slideId, section));
                if (element.Name == SlideZoomNamespace + "sldZmObj" &&
                    uint.TryParse(element.Attribute("sldId")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out uint nativeId))
                    _slideZooms.Add((part, nativeId));
            }
        }

        internal PresentationSlideOrderSource Source(XElement main, IReadOnlyDictionary<uint, Guid> nativeIds, int slideCount,
            ImmutableArray<PresentationSection> sections, IReadOnlyDictionary<string, Guid> slideParts, bool opaqueShows)
        {
            var ns = main.Name.Namespace;
            var lists = main.Elements(ns + "sldIdLst").Take(2).ToArray();
            bool editable = nativeIds.Count == slideCount && lists is [var list] && list.Elements().Count() == slideCount &&
                list.Elements().All(item => item.Name == ns + "sldId" && RelationshipId(item) is not null &&
                    TryPresentationSlideId(item, out uint id) && id is >= 256 and <= int.MaxValue);
            var ranges = ImmutableArray.CreateBuilder<PresentationSlideRangeSource>();
            if (package.Related(mainPart, "presProps") is { } path && package.TryXml(path) is { } properties)
            {
                Inspect(path, properties);
                foreach (string container in new[] { "showPr", "htmlPubPr" })
                {
                    var parents = properties.Elements(properties.Name.Namespace + container).ToArray();
                    var candidates = parents.SelectMany(parent => parent.Elements(properties.Name.Namespace + "sldRg")).Take(2).ToArray();
                    if (candidates.Length == 0) continue;
                    if (parents.Length == 1 && candidates is [var range] &&
                        int.TryParse(range.Attribute("st")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int first) &&
                        int.TryParse(range.Attribute("end")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int last) &&
                        first > 0 && last >= first && last <= slideCount)
                        ranges.Add(new(path, container, first - 1, last - 1));
                    else ranges.Add(new(path, container, -1, -1));
                }
            }
            return new(editable, InspectPresentationSectionList(main, sections), package.TrackedIdentities,
                [.. _numberedLinks], ranges.ToImmutable(), [.. _sectionZooms],
                [.. _slideZooms.Where(zoom => nativeIds.ContainsKey(zoom.NativeId))
                    .Select(zoom => new PresentationSlideZoomReference(zoom.Part, nativeIds[zoom.NativeId]))],
                InspectPresentationSlideRemoval(package, mainPart, main, slideParts, opaqueShows))
            {
                UnresolvedSlideZooms = _slideZooms.Select(zoom => zoom.NativeId).Where(id => !nativeIds.ContainsKey(id)).ToImmutableHashSet()
            };
        }
    }

    private static PresentationSectionListSource? InspectPresentationSectionList(XElement main, ImmutableArray<PresentationSection> sections)
    {
        var containers = main.Elements(main.Name.Namespace + "extLst").Take(2).ToArray();
        if (containers.Length > 1) return null;
        var extensions = SectionExtensions(containers.FirstOrDefault()).Take(2).ToArray();
        if (extensions.Length == 0) return new(false, ImmutableHashSet<Guid>.Empty);
        if (extensions is not [var extension] || extension.Elements(SectionNamespace + "sectionLst").Take(2).ToArray() is not [var list])
            return null;
        var raw = list.Elements(SectionNamespace + "section").ToArray();
        if (raw.Length == 0 || raw.Length != sections.Length) return null;
        var protectedSections = ImmutableHashSet.CreateBuilder<Guid>();
        for (int index = 0; index < raw.Length; index++)
        {
            var section = raw[index];
            if (section.Elements(SectionNamespace + "sldIdLst").Take(2).ToArray() is not [var members]) return null;
            if (!HasOnlyAttributes(section, "id", "name") || HasAdditionalSectionNodes(section, item => item == members) ||
                !HasOnlyAttributes(members) || HasAdditionalSectionNodes(members, member => member.Name == SectionNamespace + "sldId" &&
                    HasOnlyAttributes(member, "id") && !HasAdditionalSectionNodes(member, _ => false)))
                protectedSections.Add(sections[index].Id);
        }
        return new(!HasOnlyAttributes(extension, "uri") || HasAdditionalSectionNodes(extension, item => item == list) ||
            !HasOnlyAttributes(list) || HasAdditionalSectionNodes(list, item => item.Name == SectionNamespace + "section"),
            protectedSections.ToImmutable());
    }

    private static bool HasAdditionalSectionNodes(XElement parent, Func<XElement, bool> expected) =>
        parent.Nodes().Any(node => node switch
        {
            XElement element => !expected(element),
            XText text => !string.IsNullOrWhiteSpace(text.Value),
            _ => true
        });

    private static IEnumerable<XElement> SectionExtensions(XElement? container) =>
        container?.Elements(container.Name.Namespace + "ext").Where(item =>
            string.Equals(item.Attribute("uri")?.Value, SectionListExtensionUri, StringComparison.OrdinalIgnoreCase)) ?? [];

    private static bool TryNumberedSlideAction(XElement element, out XAttribute? action, out int index)
    {
        index = -1;
        action = element.Attribute("action");
        if (element.Name.LocalName is not ("hlinkClick" or "hlinkHover") ||
            (element.Name.Namespace != A && element.Name.NamespaceName != "http://purl.oclc.org/ooxml/drawingml/main") ||
            !string.IsNullOrEmpty(RelationshipId(element)) || action?.Value.StartsWith(ShowJumpAction, StringComparison.OrdinalIgnoreCase) != true ||
            !int.TryParse(action.Value.AsSpan(ShowJumpAction.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number <= 0)
            return false;
        index = number - 1;
        return true;
    }

    private static PresentationSlideOrderSource PatchPresentationSlideOrder(PackageReader package, Dictionary<string, XElement> parts,
        XElement identities, PresentationPackageLayout layout, PresentationSlideOrderEdit edit, PresentationSlideRemoval? removal,
        IReadOnlyDictionary<Guid, AttachedPresentationSlide>? added)
    {
        var source = layout.SlideOrder;
        var main = PackageXml(package, parts, layout.MainPart);
        var slideList = main.Element(main.Name.Namespace + "sldIdLst") ?? throw InvalidPresentationPatch();
        var elements = slideList.Elements(slideList.Name.Namespace + "sldId").ToArray();
        if (elements.Length != edit.Before.Length) throw InvalidPresentationPatch();
        var native = new Dictionary<Guid, uint>();
        var byId = new Dictionary<Guid, XElement>();
        for (int index = 0; index < elements.Length; index++)
        {
            var item = elements[index];
            Guid id = edit.Before[index];
            if (RelationshipId(item) is not { } relationship || !TryPresentationSlideId(item, out uint number) ||
                !string.Equals(package.Related(layout.MainPart, "slide", relationship), layout.Slides[id].Part, StringComparison.OrdinalIgnoreCase))
                throw InvalidPresentationPatch();
            native.Add(id, number);
            byId.Add(id, item);
        }
        if (edit.SectionsChanged) PatchPresentationSections(package, main, layout.MainPart, native, edit, added);
        if (!edit.OrderChanged) return source;

        if (added is not null)
            foreach (var (id, page) in added)
                byId.Add(id, new XElement(P + "sldId", new XAttribute("id", page.NativeId), new XAttribute(R + "id", page.Relationship)));
        ReplaceOrderedElements(slideList, elements, edit.After.Select(id => new XElement(byId[id])).ToArray());
        var keys = identities.Elements(Id + "object").Select(entry => Attr(entry, "key")).ToHashSet(StringComparer.Ordinal);
        for (int index = 0; index < edit.Before.Length; index++)
            if (edit.Destinations[index] < 0)
            {
                Guid id = edit.Before[index];
                string key = ReservedSlideIdPrefix + native[id].ToString(CultureInfo.InvariantCulture);
                if (keys.Add(key)) identities.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id)));
            }
        foreach (var (key, id) in source.Identities)
            if (keys.Add(key)) identities.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id)));
        foreach (var entry in identities.Elements(Id + "object").ToArray())
            if (Attr(entry, "key") is { } key)
            {
                var revised = edit.ReindexIdentity(key);
                if (revised is null) entry.Remove();
                else if (revised != key) entry.SetAttributeValue("key", revised);
            }

        foreach (var path in source.NumberedLinks.Select(reference => reference.Part).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (removal?.Parts.Contains(path) == true) continue;
            var root = parts.GetValueOrDefault(path) ?? package.Xml(path);
            foreach (var element in root.Descendants().ToArray())
                if (TryNumberedSlideAction(element, out var action, out int index) && index < edit.Destinations.Length &&
                    edit.Destinations[index] != index)
                {
                    if (edit.Destinations[index] < 0)
                    {
                        if (!IsRemovablePresentationLink(element)) throw InvalidPresentationPatch();
                        element.Remove();
                    }
                    else
                        action!.Value = action.Value[..ShowJumpAction.Length] + (edit.Destinations[index] + 1).ToString(CultureInfo.InvariantCulture);
                    parts[path] = root;
                }
        }
        foreach (var range in edit.Ranges)
        {
            var root = PackageXml(package, parts, range.Before.Part);
            var node = root.Element(root.Name.Namespace + range.Before.Container)?.Element(root.Name.Namespace + "sldRg")
                ?? throw InvalidPresentationPatch();
            node.SetAttributeValue("st", range.After.First + 1);
            node.SetAttributeValue("end", range.After.Last + 1);
        }
        var remappedRanges = edit.Ranges.ToDictionary(change => change.Before, change => change.After);
        var remappedIdentities = ImmutableDictionary.CreateBuilder<string, Guid>(StringComparer.Ordinal);
        foreach (var (key, id) in source.Identities)
            if (edit.ReindexIdentity(key) is { } revised) remappedIdentities.Add(revised, id);
        return source with
        {
            Identities = remappedIdentities.ToImmutable(),
            Ranges = [.. source.Ranges.Select(range => remappedRanges.GetValueOrDefault(range, range))],
            NumberedLinks = [.. source.NumberedLinks.Where(link => removal?.Parts.Contains(link.Part) != true &&
                (link.Index >= edit.Destinations.Length || edit.Destinations[link.Index] >= 0))
                .Select(link => link.Index >= edit.Destinations.Length ? link : link with { Index = edit.Destinations[link.Index] })],
            SectionZooms = [.. source.SectionZooms.Where(zoom => removal?.Parts.Contains(zoom.Part) != true)],
            SlideZooms = [.. source.SlideZooms.Where(zoom => removal?.Parts.Contains(zoom.Part) != true)]
        };
    }

    private static void PatchPresentationSections(PackageReader package, XElement main, string part,
        Dictionary<Guid, uint> nativeIds, PresentationSlideOrderEdit edit, IReadOnlyDictionary<Guid, AttachedPresentationSlide>? added)
    {
        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        var original = ReadPresentationSections(package, part, main, nativeIds.ToDictionary(pair => pair.Value, pair => pair.Key),
            edit.Before.ToArray(), notices);
        if (!PresentationSections.Equal(original, edit.OriginalSections)) throw InvalidPresentationPatch();
        var ns = main.Name.Namespace;
        var container = main.Element(ns + "extLst");
        var extension = SectionExtensions(container).SingleOrDefault();
        if (edit.RevisedSections.IsEmpty)
        {
            extension?.Remove();
            if (container is not null && !container.HasElements && HasOnlyAttributes(container) &&
                container.Nodes().All(node => node is XText text && string.IsNullOrWhiteSpace(text.Value))) container.Remove();
            return;
        }
        if (container is null) main.Add(container = new XElement(ns + "extLst"));
        if (extension is null) container.Add(extension = new XElement(ns + "ext", new XAttribute("uri", SectionListExtensionUri)));
        var list = extension.Element(SectionNamespace + "sectionLst");
        if (list is null) extension.Add(list = new XElement(SectionNamespace + "sectionLst", new XAttribute(XNamespace.Xmlns + "p14", SectionNamespace)));
        var elements = list.Elements(SectionNamespace + "section").ToArray();
        var originals = original.Zip(elements).ToDictionary(item => item.First.Id);
        var revised = edit.RevisedSections.Select(section =>
        {
            if (!originals.TryGetValue(section.Id, out var prior)) return WritePresentationSection(section, NativeId);
            var node = new XElement(prior.Second);
            if (prior.First.Name != section.Name) node.SetAttributeValue("name", section.Name);
            if (node.Attribute("id") is null) node.SetAttributeValue("id", ZoomGuid(section.Id));
            if (!prior.First.SlideIds.AsSpan().SequenceEqual(section.SlideIds.AsSpan()))
            {
                var members = node.Element(SectionNamespace + "sldIdLst") ?? throw InvalidPresentationPatch();
                ReplaceOrderedElements(members, members.Elements(SectionNamespace + "sldId").ToArray(),
                    section.SlideIds.Select(id => new XElement(SectionNamespace + "sldId", new XAttribute("id", NativeId(id)))).ToArray());
            }
            return node;
        }).ToArray();
        ReplaceOrderedElements(list, elements, revised);

        uint NativeId(Guid id) => nativeIds.TryGetValue(id, out uint number) ? number : added?[id].NativeId ?? throw InvalidPresentationPatch();
    }

    private static void ReplaceOrderedElements(XElement parent, XElement[] original, XElement[] revised)
    {
        int shared = Math.Min(original.Length, revised.Length);
        for (int index = 0; index < shared; index++) original[index].ReplaceWith(revised[index]);
        for (int index = shared; index < original.Length; index++) original[index].Remove();
        if (revised.Length == shared) return;
        if (shared == 0) parent.AddFirst(revised);
        else revised[shared - 1].AddAfterSelf(revised.AsSpan(shared).ToArray());
    }
}
