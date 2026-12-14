using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static string CustomShowIdentity(uint id) => $"custom-show:{id.ToString(CultureInfo.InvariantCulture)}";

    private static ImmutableArray<PresentationCustomShow> ReadCustomShows(PackageReader package, string part, XElement main,
        IReadOnlyDictionary<string, Guid> slideIds, ImmutableArray<CompatibilityNotice>.Builder notices, out Dictionary<uint, Guid> nativeIds)
    {
        nativeIds = new();
        var list = main.Element(main.Name.Namespace + "custShowLst");
        if (list is null) return [];
        XNamespace ns = main.Name.Namespace;
        var shows = ImmutableArray.CreateBuilder<PresentationCustomShow>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<Guid>();
        bool limited = !HasOnlyAttributes(list);
        int entries = 0;
        foreach (var element in list.Elements())
        {
            package.CheckCancellation();
            if (shows.Count == PresentationCustomShows.MaximumShows) { limited = true; break; }
            if (element.Name != ns + "custShow" || !TryCustomShowId(element, out uint number) || nativeIds.ContainsKey(number) ||
                Attr(element, "name") is not { } name || !PresentationCustomShows.ValidName(name) || names.Contains(name) ||
                element.Elements().Take(2).ToArray() is not [var slides] || slides.Name != ns + "sldLst")
            {
                limited = true;
                continue;
            }
            limited |= !HasOnlyAttributes(element, "id", "name") || !HasOnlyAttributes(slides);
            var members = ImmutableArray.CreateBuilder<Guid>();
            bool seenUnsupported = false;
            foreach (var item in slides.Elements())
            {
                if (members.Count == PresentationCustomShows.MaximumEntries - entries ||
                    item.Name != ns + "sld" || RelationshipId(item) is not { } relation ||
                    package.Related(part, "slide", relation) is not { } target || !slideIds.TryGetValue(target, out var id))
                {
                    seenUnsupported = true;
                    break;
                }
                limited |= item.HasElements || item.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                    attribute.Name.LocalName != "id");
                members.Add(id);
            }
            Guid showId = package.Identity(CustomShowIdentity(number));
            if (seenUnsupported || members.Count == 0 || showId == Guid.Empty || !identities.Add(showId))
            {
                limited = true;
                continue;
            }
            names.Add(name);
            nativeIds.Add(number, showId);
            entries += members.Count;
            shows.Add(new(showId, name, members.ToImmutable()));
        }
        if (limited) notices.Add(Loss("PPT-CUSTOM-SHOWS", part, "含无效幻灯片关系、重复名称或超出容量的自定义放映随原文件保留。"));
        return shows.ToImmutable();
    }

    private static Guid? ReadPresentationShowSettings(PackageReader package, string presentationPart,
        IReadOnlyDictionary<uint, Guid> nativeIds, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (package.Related(presentationPart, "presProps") is not { } part || package.TryXml(part) is not { } root) return null;
        XNamespace ns = root.Name.Namespace;
        var settings = root.Element(ns + "showPr");
        Guid? selected = null;
        if (settings?.Element(ns + "custShow") is { } reference && TryCustomShowId(reference, out uint number) &&
            nativeIds.TryGetValue(number, out Guid id)) selected = id;
        if (root.Elements().Any(element => element != settings) || settings is { } show &&
            (!HasOnlyAttributes(show, "useTimings") ||
                show.Elements().Any(element => element.Name != ns + "sldAll" && (element.Name != ns + "custShow" || selected is null))))
            notices.Add(Loss("PPT-SHOW-PROPERTIES", part, "部分放映设置仅随原文件保留。"));
        return selected;
    }

    private static bool TryCustomShowId(XElement item, out uint number) =>
        uint.TryParse(Attr(item, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static XElement? WriteCustomShowList(XNamespace ns, ImmutableArray<PresentationCustomShow> shows,
        IReadOnlyDictionary<Guid, uint> ids, Func<Guid, string> slideRelationship, XNamespace relationships) =>
        shows.IsEmpty ? null : new XElement(ns + "custShowLst", shows.Select(show => new XElement(ns + "custShow",
            new XAttribute("name", show.Name), new XAttribute("id", ids[show.Id]),
            new XElement(ns + "sldLst", show.SlideIds.Select(slide => new XElement(ns + "sld",
                new XAttribute(relationships + "id", slideRelationship(slide))))))));

    private static Dictionary<Guid, uint> PatchCustomShows(PackageReader package, Dictionary<string, XElement> parts,
        string identityPart, PresentationShowEdit edit, IReadOnlyDictionary<Guid, AttachedPresentationSlide>? added)
    {
        var main = PackageXml(package, parts, edit.MainPart);
        XNamespace ns = main.Name.Namespace;
        var slideList = main.Element(ns + "sldIdLst")?.Elements(ns + "sldId").ToArray() ?? [];
        if (slideList.Length != edit.Slides.Length) throw InvalidPresentationPatch();
        var slideRelations = new Dictionary<Guid, string>();
        var slides = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < slideList.Length; index++)
        {
            var relation = RelationshipId(slideList[index]);
            if (relation is null || package.Related(edit.MainPart, "slide", relation) is not { } target ||
                !slides.TryAdd(target, edit.Slides[index])) throw InvalidPresentationPatch();
            slideRelations.Add(edit.Slides[index], relation);
        }
        if (added is not null)
            foreach (var (id, page) in added) slideRelations.Add(id, page.Relationship);

        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        var original = ReadCustomShows(package, edit.MainPart, main, slides, notices, out var native);
        if (!PresentationCustomShows.Equal(original, edit.Before)) throw InvalidPresentationPatch();
        var numbers = native.ToDictionary(pair => pair.Value, pair => pair.Key);
        if (!PresentationCustomShows.Equal(edit.Before, edit.After))
        {
            if (notices.Count != 0) throw InvalidPresentationPatch();
            var identities = PackageXml(package, parts, identityPart);
            var reserved = new HashSet<uint>();
            const string keyPrefix = "custom-show:";
            foreach (var item in identities.Elements(Id + "object"))
                if (Attr(item, "key") is { } key && key.StartsWith(keyPrefix, StringComparison.Ordinal) &&
                    uint.TryParse(key.AsSpan(keyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out uint value))
                    reserved.Add(value);
            foreach (var (number, id) in native)
                if (reserved.Add(number))
                    identities.Add(new XElement(Id + "object", new XAttribute("key", CustomShowIdentity(number)), new XAttribute("id", id)));
            uint next = 0;
            foreach (var show in edit.After)
            {
                if (numbers.ContainsKey(show.Id)) continue;
                while (reserved.Contains(next)) next++;
                numbers.Add(show.Id, next);
                var key = CustomShowIdentity(next++);
                identities.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", show.Id)));
            }
            // Deleted native identifiers stay reserved while imported action links can still refer to them.
            var relationNamespace = slideList.SelectMany(item => item.Attributes())
                .FirstOrDefault(attribute => attribute.Name.LocalName == "id" && attribute.Name.Namespace != XNamespace.None)?.Name.Namespace ?? R;
            var replacement = WriteCustomShowList(ns, edit.After, numbers, id => slideRelations[id], relationNamespace);
            if (main.Element(ns + "custShowLst") is { } prior)
            {
                if (replacement is null) prior.Remove();
                else prior.ReplaceWith(replacement);
            }
            else if (replacement is not null)
                InsertShowElement(main, replacement, "photoAlbum", "custDataLst", "defaultTextStyle", "extLst");
        }

        if (!edit.DefaultChanged) return numbers;
        XElement properties;
        if (package.Related(edit.MainPart, "presProps") is { } existing)
        {
            properties = PackageXml(package, parts, existing);
            if (properties.Name != ns + "presentationPr") throw InvalidPresentationPatch();
        }
        else
        {
            if (edit.DefaultShowId is null) return numbers;
            string type = (ns == P ? OfficeRelationship : StrictRelationship) + "presProps";
            string part = AttachLocalXmlPart(package, edit.MainPart, "presProps", type, DeckMime + "presProps+xml",
                "rIdShowProperties", parts, out _);
            parts.Add(part, properties = new XElement(ns + "presentationPr"));
        }
        var settings = properties.Element(ns + "showPr");
        if (settings is null)
        {
            settings = new XElement(ns + "showPr");
            InsertShowElement(properties, settings, "clrMru", "extLst");
        }
        var range = edit.DefaultShowId is { } selected ? new XElement(ns + "custShow", new XAttribute("id", numbers[selected])) :
            new XElement(ns + "sldAll");
        settings.Elements().Where(element => element.Name.Namespace == ns &&
            element.Name.LocalName is "sldAll" or "sldRg" or "custShow").Remove();
        InsertShowElement(settings, range, "penClr", "extLst");
        return numbers;
    }

    private static void InsertShowElement(XElement parent, XElement child, params string[] successors)
    {
        var next = parent.Elements().FirstOrDefault(element => element.Name.Namespace == child.Name.Namespace &&
            successors.Contains(element.Name.LocalName, StringComparer.Ordinal));
        if (next is null) parent.Add(child);
        else next.AddBeforeSelf(child);
    }

    private static void WritePresentationShowSettings(PackageWriter package, PresentationDocument document, IReadOnlyDictionary<Guid, uint> nativeIds,
        List<(string Id, string Type, string Target)> relationships)
    {
        bool timings = document.Slides.Any(slide => slide.Rehearsal is not null);
        if (!timings && document.DefaultCustomShowId is null) return;
        relationships.Add(("rIdShowProperties", "presProps", "presProps.xml"));
        package.Add("ppt/presProps.xml", new XElement(P + "presentationPr", DeckNamespaces(),
            new XElement(P + "showPr", timings ? new XAttribute("useTimings", 1) : null,
                document.DefaultCustomShowId is { } id ? new XElement(P + "custShow", new XAttribute("id", nativeIds[id])) : null)),
            DeckMime + "presProps+xml");
    }
}
