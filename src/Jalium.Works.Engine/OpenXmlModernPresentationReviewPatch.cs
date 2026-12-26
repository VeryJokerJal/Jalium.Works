using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchModernPresentationReview(PackageReader package, PresentationPackageLayout layout,
        IReadOnlyDictionary<Guid, PresentationSourceSlide> slides, PresentationModernReviewEdit edit,
        PresentationInsertionWriter? insertion, Dictionary<string, XElement> parts, HashSet<string> deleted, Action<string, Guid, bool> remember)
    {
        var ns = ModernReviewNamespace;
        if (!edit.Authors.IsEmpty)
        {
            XElement roster;
            if (layout.Review.Modern.AuthorsPart is { } authorPart) roster = PackageXml(package, parts, authorPart);
            else
            {
                string path = AttachLocalXmlPart(package, layout.MainPart, "works-authors", ModernReviewRelationship + "authors",
                    ModernAuthorsMime, "rIdWorksModernAuthors", parts, out _);
                parts.Add(path, roster = new XElement(ns + "authorLst", new XAttribute(XNamespace.Xmlns + "p188", ns)));
            }
            foreach (var author in edit.Authors)
            {
                var node = new XElement(ns + "author", new XAttribute("id", ModernCommentGuid(author.Id)), new XAttribute("name", author.Name),
                    new XAttribute("initials", author.Initials), new XAttribute("userId", LocalCommentUserPrefix + author.Id.ToString("D")),
                    new XAttribute("providerId", ""));
                if (roster.Elements(ns + "author").LastOrDefault() is { } last) last.AddAfterSelf(node);
                else roster.AddFirst(node);
            }
        }

        string directory = layout.MainPart[..(layout.MainPart.LastIndexOf('/') + 1)] + "comments/";
        var templates = new Dictionary<string, Dictionary<Guid, XElement>>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in edit.Pages)
        {
            package.CheckCancellation();
            var source = page.Source ?? insertion?.ModernPage(page.SlideId) ?? throw InvalidPresentationPatch();
            string slidePart = page.Source is not null ? slides[page.SlideId].Part :
                insertion?.Pages[page.SlideId].Part ?? throw InvalidPresentationPatch();
            string path;
            XElement list;
            if (source.Part is { } previous)
            {
                path = previous;
                list = PackageXml(package, parts, path);
            }
            else
            {
                path = AttachPackagePart(package, slidePart, directory, "modern-comment-works", ".xml",
                    ModernReviewRelationship + "comments", ModernCommentsMime, "rIdWorksModernComments", parts, null, out string relationship);
                parts.Add(path, list = new XElement(ns + "cmLst", new XAttribute(XNamespace.Xmlns + "p188", ns),
                    new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "pc", PresentationCommandNamespace),
                    new XAttribute(XNamespace.Xmlns + "ac", DrawingCommandNamespace)));
                var slide = PackageXml(package, parts, slidePart);
                var pns = slide.Name.Namespace;
                var root = slide.Element(pns + "extLst");
                if (root is null) slide.Add(root = new XElement(pns + "extLst"));
                XNamespace rel = pns == P ? R : StrictRelationship.TrimEnd('/');
                root.Add(new XElement(pns + "ext", new XAttribute("uri", ModernCommentsExtension),
                    new XElement(ns + "commentRel", new XAttribute(rel + "id", relationship))));
            }

            var native = list.Elements(ns + "cm").ToLookup(node => ReadModernGuid((string?)node.Attribute("id")));
            Dictionary<uint, XElement>? objects = null;
            foreach (var change in page.Changes)
            {
                package.CheckCancellation();
                var thread = change.Thread;
                if (thread is null)
                {
                    var removed = source.Threads[change.ThreadId];
                    Find(removed.NativeId).Remove();
                    remember(PresentationReviewIdentity.ModernKey(page.SlideId, removed.NativeId, "thread"), change.ThreadId, true);
                    foreach (var (id, nativeId) in removed.Messages)
                    {
                        remember(PresentationReviewIdentity.ModernKey(page.SlideId, nativeId, "message"), id, true);
                        remember(PresentationReviewIdentity.ModernKey(page.SlideId, nativeId, "parent"), id, true);
                        remember(PresentationReviewIdentity.ModernKey(page.SlideId, nativeId, "undated"), id, true);
                    }
                    continue;
                }

                XElement comment;
                Guid rootId;
                int firstReply = 0;
                if (change.NativeId is { } originalId)
                {
                    rootId = originalId;
                    comment = Find(rootId);
                    if (change.Resolved is { } resolved) comment.SetAttributeValue("status", resolved ? "resolved" : "active");
                }
                else
                {
                    var root = change.Added[0];
                    rootId = root.NativeId;
                    var target = thread.Anchor.ObjectId is { } objectId ? FindDrawing(objectId) : null;
                    var anchor = WriteModernCommentAnchor(source, target, thread.Anchor.TextRange);
                    if (change.Template is { } template)
                    {
                        // Always read the original XML, even if the source thread was
                        // modified or deleted in the same transaction.
                        if (!templates.TryGetValue(template.Part, out var originals))
                        {
                            originals = package.Xml(template.Part).Elements(ns + "cm")
                                .ToDictionary(item => ReadModernGuid((string?)item.Attribute("id")) ?? throw InvalidPresentationPatch());
                            templates.Add(template.Part, originals);
                        }
                        comment = new XElement(originals[template.NativeId]);
                        comment.SetAttributeValue("id", ModernCommentGuid(rootId));
                        if (((string?)comment.Attribute("status") is "resolved" or "closed") != thread.Resolved)
                            comment.SetAttributeValue("status", thread.Resolved ? "resolved" : "active");
                        if (thread.Anchor.TextRange is not null)
                        {
                            // The native slide copy has identical text. Preserve the exact position, optional
                            // length and context, and only retarget its slide and drawing monikers.
                            var marker = DrawingCommandNamespace + "txMk";
                            var originalMarker = comment.Element(DrawingCommandNamespace + "txMkLst")?.Element(marker)
                                ?? throw InvalidPresentationPatch();
                            anchor.Element(marker)!.ReplaceWith(new XElement(originalMarker));
                        }
                        ModernAnchorNodes(comment).Remove();
                        comment.AddFirst(anchor);
                        firstReply = 1;
                        foreach (var reply in comment.Elements(ns + "replyLst").Elements(ns + "reply"))
                            reply.SetAttributeValue("id", ModernCommentGuid(change.Added[firstReply++].NativeId));
                        if (firstReply != template.MessageCount) throw InvalidPresentationPatch();
                    }
                    else
                    {
                        firstReply = 1;
                        comment = WriteModernComment(root, thread.Resolved);
                        var position = target is null ? thread.Anchor.OriginalPosition : new SlideCommentPosition(0, 0);
                        comment.AddFirst(anchor, new XElement(ns + "pos", new XAttribute("x", Emu(position.X)), new XAttribute("y", Emu(position.Y))));
                    }
                    if (list.Elements(ns + "cm").LastOrDefault() is { } last) last.AddAfterSelf(comment);
                    else list.AddFirst(comment);
                    remember(PresentationReviewIdentity.ModernKey(page.SlideId, rootId, "thread"), thread.Id, false);
                }
                foreach (var addition in change.Added)
                {
                    remember(PresentationReviewIdentity.ModernKey(page.SlideId, addition.NativeId, "message"), addition.Message.Id, false);
                    if (addition.Parent is { } parent && parent != rootId)
                        remember(PresentationReviewIdentity.ModernKey(page.SlideId, addition.NativeId, "parent"), parent, false);
                    if (!addition.Message.CreatedAt.HasValue)
                        remember(PresentationReviewIdentity.ModernKey(page.SlideId, addition.NativeId, "undated"), addition.NativeId, false);
                }
                if (firstReply == change.Added.Length) continue;
                var replies = comment.Element(ns + "replyLst");
                if (replies is null)
                {
                    replies = new XElement(ns + "replyLst");
                    if ((comment.Element(ns + "txBody") ?? comment.Element(ns + "extLst")) is { } successor) successor.AddBeforeSelf(replies);
                    else comment.Add(replies);
                }
                foreach (var addition in change.Added.AsSpan()[firstReply..])
                {
                    var reply = WriteModernComment(addition, false);
                    if (replies.Elements(ns + "reply").LastOrDefault() is { } last) last.AddAfterSelf(reply);
                    else replies.AddFirst(reply);
                }
            }
            if (source.CanPrune && !list.Elements(ns + "cm").Any())
            {
                RemoveModernCommentExtension(PackageXml(package, parts, slidePart));
                var relations = PackageXml(package, parts, WorksheetRelationshipsPath(slidePart));
                relations.Elements(Relations + "Relationship").Single(item => Attr(item, "Id") == source.Relationship &&
                    Attr(item, "Type") == ModernReviewRelationship + "comments").Remove();
                PackageXml(package, parts, "[Content_Types].xml").Elements(Types + "Override").Where(item =>
                    Attr(item, "PartName") is { } name && string.Equals(Uri.UnescapeDataString(name.TrimStart('/')), path,
                        StringComparison.OrdinalIgnoreCase)).Remove();
                deleted.Add(path);
                if (package.ContainsPart(WorksheetRelationshipsPath(path))) deleted.Add(WorksheetRelationshipsPath(path));
            }

            XElement Find(Guid id) => native[id].SingleOrDefault() ?? throw InvalidPresentationPatch();

            PresentationModernDrawingAnchor FindDrawing(Guid id)
            {
                if (source.Drawings.TryGetValue(id, out var drawing)) return drawing;
                if (parts.TryGetValue(slidePart, out var content) && slides.TryGetValue(page.SlideId, out var existing) &&
                    existing.Shapes.TryGetValue(id, out var binding))
                {
                    objects ??= UniquePresentationShapes(Child(Child(content, "cSld"), "spTree"));
                    if (objects.TryGetValue(binding.NativeId, out var shape) && ModernDrawingAnchor(shape, binding.NativeId) is { } appended)
                        return appended;
                }
                throw InvalidPresentationPatch();
            }
        }
    }

    private static void RemoveModernCommentExtension(XElement slide)
    {
        var extension = ModernCommentExtensions(slide).Single();
        var extensions = extension.Parent ?? throw InvalidPresentationPatch();
        extension.Remove();
        if (HasOnlyAttributes(extensions) && extensions.Nodes().All(node => node is XText whitespace && string.IsNullOrWhiteSpace(whitespace.Value)))
            extensions.Remove();
    }

    private static XElement WriteModernComment(PresentationModernMessageEdit addition, bool resolved)
    {
        var ns = ModernReviewNamespace;
        var message = addition.Message;
        return new XElement(ns + (addition.Parent.HasValue ? "reply" : "cm"),
            new XAttribute("id", ModernCommentGuid(addition.NativeId)),
            new XAttribute("authorId", ModernCommentGuid(addition.AuthorId ?? throw InvalidPresentationPatch())),
            new XAttribute("created", (message.CreatedAt ?? DateTimeOffset.UnixEpoch).ToString("o", CultureInfo.InvariantCulture)),
            resolved ? new XAttribute("status", "resolved") : null,
            new XElement(ns + "txBody", new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
                PresentationTextEdit.Paragraphs(message.Body).Select(paragraph => new XElement(A + "p",
                    new XElement(A + "r", new XElement(A + "t", paragraph))))));
    }

    private static XElement WriteModernCommentAnchor(PresentationModernReviewPageSource page, PresentationModernDrawingAnchor? drawing,
        SlideCommentTextRange? range)
    {
        var pc = PresentationCommandNamespace;
        var ac = DrawingCommandNamespace;
        if (range is not null && drawing?.Moniker != "spMk") throw InvalidPresentationPatch();
        return new XElement(drawing is null ? pc + "sldMkLst" : ac + (range is null ? "deMkLst" : "txMkLst"), new XElement(pc + "docMk"),
            new XElement(pc + "sldMk", new XAttribute("sldId", page.SlideNumber),
                page.SlideCreationId is { } creation ? new XAttribute("cId", creation) : null),
            drawing is null ? null : new XElement(ac + drawing.Moniker, new XAttribute("id", drawing.Id),
                drawing.CreationId is { } id ? new XAttribute("creationId", ModernCommentGuid(id)) : null),
            range is null ? null : new XElement(ac + "txMk", new XAttribute("cp", range.Start), new XAttribute("len", range.Length)));
    }
}
