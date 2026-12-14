using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static string? PatchPresentationReview(PackageReader package, PresentationPackageLayout layout,
        IReadOnlyDictionary<Guid, PresentationSourceSlide> slides, PresentationReviewEdit edit,
        XElement identities, Dictionary<string, XElement> parts, HashSet<string> deleted)
    {
        var mainNamespace = package.Xml(layout.MainPart).Name.Namespace;
        string typePrefix = mainNamespace == P ? OfficeRelationship : StrictRelationship;
        string directory = layout.MainPart[..(layout.MainPart.LastIndexOf('/') + 1)];
        string? authorsPart = layout.Review.AuthorsPart;
        if (!edit.Authors.IsEmpty)
        {
            XElement authorList;
            if (authorsPart is null)
            {
                authorsPart = AttachLocalXmlPart(package, layout.MainPart, "commentAuthors", typePrefix + "commentAuthors",
                    DeckMime + "commentAuthors+xml", "rIdWorksCommentAuthors", parts, out _);
                parts.Add(authorsPart, authorList = new XElement(mainNamespace + "cmAuthorLst"));
            }
            else authorList = PackageXml(package, parts, authorsPart);
            var ns = authorList.Name.Namespace;
            var existing = authorList.Elements(ns + "cmAuthor").Where(node => TryUInt(node, "id", out _))
                .ToDictionary(node => (uint)node.Attribute("id")!);
            foreach (var author in edit.Authors)
            {
                if (existing.TryGetValue(author.Id, out var node))
                    node.SetAttributeValue("lastIdx", author.LastIndex);
                else
                {
                    var added = new XElement(ns + "cmAuthor", new XAttribute("id", author.Id), new XAttribute("name", author.Name),
                        new XAttribute("initials", author.Initials), new XAttribute("lastIdx", author.LastIndex),
                        new XAttribute("clrIdx", author.Id % 8));
                    if (authorList.Elements(ns + "cmAuthor").LastOrDefault() is { } last) last.AddAfterSelf(added);
                    else authorList.AddFirst(added);
                }
            }
        }

        identities.Elements(Id + "object").Where(item => Attr(item, "key")?.StartsWith(PresentationReviewIdentity.OrderPrefix,
            StringComparison.Ordinal) == true).Remove();
        for (int index = 0; index < edit.ThreadOrder.Length; index++)
            identities.Add(new XElement(Id + "object", new XAttribute("key", PresentationReviewIdentity.OrderPrefix + index.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("id", edit.ThreadOrder[index])));
        var identityEntries = identities.Elements(Id + "object").Where(item => Attr(item, "key") is { } key &&
            (key.StartsWith("ppt-review-native:", StringComparison.Ordinal) || key.StartsWith("ppt-review-modern:", StringComparison.Ordinal)))
            .ToLookup(item => Attr(item, "key")!, StringComparer.Ordinal);

        foreach (var page in edit.Pages)
        {
            package.CheckCancellation();
            string path;
            XElement list;
            if (page.Source.Part is { } previous)
            {
                path = previous;
                list = PackageXml(package, parts, path);
            }
            else
            {
                path = AttachPackagePart(package, page.SlidePart, directory + "comments/", "comment-works", ".xml",
                    typePrefix + "comments", DeckMime + "comments+xml", "rIdWorksComments", parts, null, out _);
                parts.Add(path, list = new XElement(mainNamespace + "cmLst"));
            }
            XNamespace ns = list.Name.Namespace;
            var byKey = list.Elements(ns + "cm").Where(node => ReadPresentationCommentKey(node).HasValue)
                .ToLookup(node => ReadPresentationCommentKey(node)!.Value);
            var removed = page.Deleted.ToHashSet();
            foreach (var (message, native) in page.Source.Messages)
            {
                if (removed.Contains(message)) Find(message).Remove();
                Remember(PresentationReviewIdentity.Key(page.SlideId, native.Key, thread: true), native.Thread, removed.Contains(message));
                Remember(PresentationReviewIdentity.Key(page.SlideId, native.Key, thread: false), message, removed.Contains(message));
            }
            foreach (var updated in page.Updated)
            {
                var item = Find(updated.Id);
                if (updated.Position is { } position)
                {
                    var pos = item.Element(ns + "pos") ?? throw InvalidPresentationPatch();
                    pos.SetAttributeValue("x", Emu(position.X));
                    pos.SetAttributeValue("y", Emu(position.Y));
                }
                if (updated.Resolved is { } resolved)
                {
                    var extensions = item.Element(ns + "extLst");
                    if (extensions is null) item.Add(extensions = new XElement(ns + "extLst"));
                    var review = extensions.Elements(ns + "ext").SingleOrDefault(item =>
                        string.Equals(Attr(item, "uri"), ReviewExtension, StringComparison.OrdinalIgnoreCase));
                    if (review is null) extensions.Add(review = new XElement(ns + "ext", new XAttribute("uri", ReviewExtension)));
                    var metadata = review.Element(ReviewNamespace + "comment");
                    if (metadata is null)
                    {
                        review.Add(metadata = new XElement(ReviewNamespace + "comment", new XAttribute("thread", updated.Thread),
                            new XAttribute("message", updated.Id)));
                        var pos = item.Element(ns + "pos");
                        if (PresentationCommentReader.ReadPoint(pos, EmuPerPoint) is { } nativePoint)
                        {
                            metadata.SetAttributeValue("x", nativePoint.X);
                            metadata.SetAttributeValue("y", nativePoint.Y);
                        }
                    }
                    metadata.SetAttributeValue("resolved", resolved ? "1" : null);
                }
            }
            foreach (var addition in page.Added)
            {
                var node = WritePresentationComment(ns, addition.Key, addition.Thread, addition.Message, addition.Parent, addition.Position);
                if (list.Elements(ns + "cm").LastOrDefault() is { } last) last.AddAfterSelf(node);
                else list.AddFirst(node);
            }
            if (!list.Elements(ns + "cm").Any())
            {
                var relations = PackageXml(package, parts, WorksheetRelationshipsPath(page.SlidePart));
                var relation = relations.Elements(Relations + "Relationship").Single(item =>
                    IsOfficeRelationship(Attr(item, "Type") ?? "", "comments") &&
                    string.Equals(package.Related(page.SlidePart, "comments", Attr(item, "Id")), path, StringComparison.OrdinalIgnoreCase));
                relation.Remove();
                PackageXml(package, parts, "[Content_Types].xml").Elements(Types + "Override").Where(item =>
                    Attr(item, "PartName") is { } name && string.Equals(Uri.UnescapeDataString(name.TrimStart('/')), path,
                        StringComparison.OrdinalIgnoreCase)).Remove();
                deleted.Add(path);
                if (package.ContainsPart(WorksheetRelationshipsPath(path))) deleted.Add(WorksheetRelationshipsPath(path));
            }

            XElement Find(Guid message) => byKey[page.Source.Messages[message].Key].SingleOrDefault() ?? throw InvalidPresentationPatch();
        }
        if (edit.Modern is { } modern) PatchModernPresentationReview(package, layout, slides, modern, parts, deleted, Remember);
        return authorsPart;

        void Remember(string key, Guid id, bool removed)
        {
            var entries = identityEntries[key];
            foreach (var entry in entries) if (entry.Parent is not null) entry.Remove();
            if (!removed) identities.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id)));
        }
    }
}
