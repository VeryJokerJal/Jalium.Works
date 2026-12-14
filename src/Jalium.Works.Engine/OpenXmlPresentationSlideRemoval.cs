using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    internal static bool IsOwnedPresentationPart(string type) =>
        type == ModernReviewRelationship + "comments" || WorksheetOfficeRelationshipName(type) is
            "notesSlide" or "comments" or "image" or "audio" or "video" or "media" or "chart" or "chartUserShapes" or
            "package" or "oleObject" or "diagramData" or "diagramLayout" or "diagramQuickStyle" or "diagramColors";

    private static PresentationSlideRemovalSource InspectPresentationSlideRemoval(PackageReader package, string part, XElement main,
        IReadOnlyDictionary<string, Guid> slides, bool opaqueShows)
    {
        var ns = main.Name.Namespace;
        var list = main.Element(ns + "sldIdLst");
        var shows = main.Element(ns + "custShowLst");
        var relationships = ImmutableDictionary.CreateBuilder<Guid, string>();
        foreach (var entry in list?.Elements(ns + "sldId") ?? [])
            if (RelationshipId(entry) is { } id && package.Related(part, "slide", id) is { } path &&
                slides.TryGetValue(path, out var slide)) relationships.TryAdd(slide, id);
        var ids = relationships.Values.ToHashSet(StringComparer.Ordinal);
        var opaque = main.DescendantsAndSelf().Attributes().Where(attribute => IsReference(attribute) && ids.Contains(attribute.Value) &&
            !IsMembership(attribute))
            .Select(attribute => attribute.Value).ToImmutableHashSet(StringComparer.Ordinal);

        ImmutableArray<PackageLocalRelationship> edges = [.. package.LocalRelationships()];
        var links = ImmutableHashSet.CreateBuilder<(string Part, string Relationship)>();
        foreach (var owner in edges.Where(edge => slides.ContainsKey(edge.Target) &&
            !string.Equals(edge.Owner, part, StringComparison.OrdinalIgnoreCase) &&
            (IsOfficeRelationship(edge.Type, "slide") || IsOfficeRelationship(edge.Type, "hyperlink")))
            .GroupBy(edge => edge.Owner, StringComparer.OrdinalIgnoreCase))
        {
            package.CheckCancellation();
            if (owner.Key.Length == 0 || package.TryXml(owner.Key) is not { } root) continue;
            var references = root.DescendantsAndSelf().Attributes().Where(IsReference)
                .ToLookup(attribute => attribute.Value, StringComparer.Ordinal);
            foreach (var edge in owner)
                if (references[edge.Id].Any() && references[edge.Id].All(attribute => attribute.Name.LocalName == "id" &&
                    attribute.Parent is { } link && IsRemovablePresentationLink(link) &&
                    string.Equals((string?)link.Attribute("action"), SlidePartAction, StringComparison.OrdinalIgnoreCase)))
                    links.Add((edge.Owner, edge.Id));
        }
        var resolved = edges.ToLookup(edge => edge.Owner, StringComparer.OrdinalIgnoreCase);
        return new(edges, relationships.ToImmutable(), opaque, links.ToImmutable(), opaqueShows,
            package.UnresolvedRelationshipOwners(resolved).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase), package.PartsWithoutContentType());

        bool IsMembership(XAttribute attribute)
        {
            if (attribute.Name.LocalName != "id" || attribute.Parent is not { } item) return false;
            if (list is not null && item.Name == ns + "sldId" && item.Parent == list) return true;
            return !opaqueShows && shows is not null && item.Name == ns + "sld" &&
                item.Parent is { Parent: { } show } members && members.Name == ns + "sldLst" &&
                show.Name == ns + "custShow" && show.Parent == shows;
        }
    }

    private static bool IsReference(XAttribute attribute) =>
        attribute.Name.Namespace == R || attribute.Name.NamespaceName == StrictRelationship.TrimEnd('/');

    private static bool IsRemovablePresentationLink(XElement element) =>
        (element.Name.LocalName is "hlinkClick" or "hlinkHover") &&
        (element.Name.Namespace == A || element.Name.NamespaceName == "http://purl.oclc.org/ooxml/drawingml/main") &&
        element.Parent is { } parent && (parent.Name.LocalName == "cNvPr" &&
            (parent.Name.Namespace == P || parent.Name.NamespaceName == "http://purl.oclc.org/ooxml/presentationml/main") ||
            parent.Name.Namespace == element.Name.Namespace && (parent.Name.LocalName is "cNvPr" or "rPr" or "defRPr" or "endParaRPr")) &&
        !element.Ancestors().Any(ancestor => ancestor.Name.LocalName == "ext" &&
            (ancestor.Name.Namespace == element.Name.Namespace || ancestor.Name.Namespace == P ||
                ancestor.Name.NamespaceName == "http://purl.oclc.org/ooxml/presentationml/main")) &&
        element.Nodes().All(node => node is XText text && string.IsNullOrWhiteSpace(text.Value)) &&
        element.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
            attribute.Name.LocalName == "id" && IsReference(attribute) ||
            attribute.Name.Namespace == XNamespace.None && (attribute.Name.LocalName is "action" or "tooltip" or "history" or "highlightClick"));

    private static void PatchRemovedPresentationParts(PackageReader package, Dictionary<string, XElement> parts,
        PresentationSlideRemoval removal, string mainPart, HashSet<string> deleted)
    {
        foreach (var path in removal.Parts)
        {
            package.CheckCancellation();
            deleted.Add(path);
            string relations = WorksheetRelationshipsPath(path);
            if (package.ContainsPart(relations)) deleted.Add(relations);
        }
        foreach (var group in removal.Relationships.GroupBy(edge => edge.Owner, StringComparer.OrdinalIgnoreCase))
        {
            var ids = group.Select(edge => edge.Id).ToHashSet(StringComparer.Ordinal);
            var relations = PackageXml(package, parts, WorksheetRelationshipsPath(group.Key));
            relations.Elements(Relations + "Relationship").Where(item => Attr(item, "Id") is { } id && ids.Contains(id)).Remove();
            var owner = PackageXml(package, parts, group.Key);
            if (!string.Equals(group.Key, mainPart, StringComparison.OrdinalIgnoreCase))
                owner.Descendants().Where(node => RelationshipId(node) is { } id && ids.Contains(id) &&
                    IsRemovablePresentationLink(node)).Remove();
            if (owner.DescendantsAndSelf().Attributes().Any(attribute => IsReference(attribute) && ids.Contains(attribute.Value)))
                throw InvalidPresentationPatch();
        }
        var types = PackageXml(package, parts, "[Content_Types].xml");
        types.Elements(Types + "Override").Where(item => Attr(item, "PartName") is { } name &&
            deleted.Contains(Uri.UnescapeDataString(name.TrimStart('/')))).Remove();
    }
}
