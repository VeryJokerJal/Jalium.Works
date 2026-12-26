using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace ModernReviewNamespace = "http://schemas.microsoft.com/office/powerpoint/2018/8/main";
    private static readonly XNamespace PresentationCommandNamespace = "http://schemas.microsoft.com/office/powerpoint/2013/main/command";
    private static readonly XNamespace DrawingCommandNamespace = "http://schemas.microsoft.com/office/drawing/2013/main/command";
    private const string ModernCommentsExtension = "{6950BFC3-D8DA-4A85-94F7-54DA5524770B}";
    private const string ModernCommentsMime = "application/vnd.ms-powerpoint.comments+xml";
    private const string ModernAuthorsMime = "application/vnd.ms-powerpoint.authors+xml";
    private const string LocalCommentUserPrefix = "urn:jalium:works:review:";

    private sealed partial class PresentationCommentReader
    {
        private readonly PresentationModernReviewSource _modernAuthors;
        private readonly Dictionary<Guid, PresentationModernReviewPageSource> _modernPages = [];
        private readonly HashSet<Guid> _modernCommentIds = [];

        private PresentationModernReviewSource ReadModernAuthors(string presentationPart)
        {
            const string type = ModernReviewRelationship + "authors";
            int count = _package.RelationshipCount(presentationPart, type);
            string? part = _package.Related(presentationPart, type);
            var authors = ImmutableDictionary.CreateBuilder<Guid, PresentationModernCommentAuthor>();
            if (count == 0) return new(null, false, true, authors.ToImmutable());
            var root = part is null ? null : _package.TryXml(part);
            if (root?.Name != ModernReviewNamespace + "authorLst")
            {
                ModernLimited(part ?? presentationPart);
                return new(part, true, false, authors.ToImmutable());
            }
            bool limited = false;
            var ambiguous = new HashSet<Guid>();
            foreach (var node in root.Elements(ModernReviewNamespace + "author"))
            {
                _package.CheckCancellation();
                var id = ReadId(node, "id");
                string name = Attr(node, "name") ?? "";
                string initials = Attr(node, "initials") ?? "";
                if (id is not { } key || authors.Count >= SlideComments.MaximumMessages || string.IsNullOrWhiteSpace(name) ||
                    !SlideComments.ValidText(name, SlideComments.MaximumAuthor) || !SlideComments.ValidText(initials, SlideComments.MaximumInitials))
                {
                    limited = true;
                    continue;
                }
                bool local = Attr(node, "userId") == LocalCommentUserPrefix + key.ToString("D") && Attr(node, "providerId") == "";
                if (!authors.TryAdd(key, new(key, name, initials, local)))
                {
                    ambiguous.Add(key);
                    limited = true;
                }
            }
            foreach (var id in ambiguous) authors.Remove(id);
            bool editable = count == 1 && _package.IsExclusivelyRelated(part!) && _package.ContentTypeOf(part!) == ModernAuthorsMime;
            if (limited || !editable) ModernLimited(part!);
            return new(part, true, editable, authors.ToImmutable());
        }

        internal void Read(string slidePart, XElement slide, Guid slideId, uint slideNumber, ImmutableArray<SlideObject> shapes,
            IReadOnlyDictionary<uint, Guid> shapeIds, IReadOnlyDictionary<uint, XElement> shapeElements)
        {
            ReadClassic(slidePart, slideId);
            const string type = ModernReviewRelationship + "comments";
            int count = _package.RelationshipCount(slidePart, type);
            var extensions = ModernCommentExtensions(slide).Take(2).ToArray();
            if (count == 0 && extensions.Length == 0 && (!_modernAuthors.HasAuthors || _pages[slideId].Part is not null)) return;

            var links = extensions.SelectMany(node => node.Elements(ModernReviewNamespace + "commentRel")).Take(2).ToArray();
            string? relationship = links is [var link] ? RelationshipId(link) : null;
            string? part = _package.Related(slidePart, type, relationship) ?? _package.Related(slidePart, type);
            var drawings = ImmutableDictionary.CreateBuilder<Guid, PresentationModernDrawingAnchor>();
            var visibleShapes = SlideObjectTree.Project(shapes, includeGroups: true).ToDictionary(shape => shape.Id);
            foreach (var (id, objectId) in shapeIds)
                if (shapeElements.TryGetValue(id, out var element) && ModernDrawingAnchor(element, id) is { } drawing)
                    drawings.TryAdd(objectId, drawing with
                    {
                        CanAnchorText = visibleShapes.TryGetValue(objectId, out var targetShape) && CanMapModernText(element, targetShape)
                    });
            uint? creationId = ModernSlideCreationId(slide);
            var bindings = ImmutableDictionary.CreateBuilder<Guid, PresentationModernCommentBinding>();
            var textAnchors = ImmutableArray.CreateBuilder<PresentationModernTextAnchor>();
            bool editable = false, prune = false;
            if (part is null)
            {
                editable = count == 0 && extensions.Length == 0 && !slide.Descendants(ModernReviewNamespace + "commentRel").Any();
                if (!editable) ModernLimited(slidePart, slideId);
            }
            else if (_package.TryXml(part) is { } list && list.Name == ModernReviewNamespace + "cmLst")
            {
                var document = slide.Name.Namespace;
                editable = count == 1 && extensions.Length == 1 && slide.Elements(document + "extLst").Take(2).Count() == 1 &&
                    relationship is not null && _package.Related(slidePart, type, relationship) == part &&
                    _package.ContentTypeOf(part) == ModernCommentsMime && _package.IsExclusivelyRelated(part);
                prune = editable && extensions is [var extension] && HasOnlyAttributes(extension, "uri") &&
                    links is [var reference] && extension.Nodes().All(node => node == reference || node is XText white && string.IsNullOrWhiteSpace(white.Value)) &&
                    reference.Attributes().Count(attribute => !attribute.IsNamespaceDeclaration) == 1 && !reference.Nodes().Any() &&
                    HasOnlyAttributes(list) && list.Nodes().All(node => node is XElement item &&
                        item.Name == ModernReviewNamespace + "cm" || node is XText white && string.IsNullOrWhiteSpace(white.Value)) &&
                    _package.CanDetachPart(slidePart, part, type);
                bool limited = !editable || list.Elements().Any(item => item.Name != ModernReviewNamespace + "cm");
                var nativeIds = new HashSet<Guid>();
                var duplicateIds = new HashSet<Guid>();
                foreach (var node in list.Descendants().Where(item => item.Name == ModernReviewNamespace + "cm" || item.Name == ModernReviewNamespace + "reply"))
                {
                    _package.CheckCancellation();
                    if (ReadId(node, "id") is not { } id) continue;
                    _modernCommentIds.Add(id);
                    if (!nativeIds.Add(id)) duplicateIds.Add(id);
                }
                var targets = drawings.ToDictionary(item => item.Value.Id, item => item.Key);
                foreach (var node in list.Elements(ModernReviewNamespace + "cm"))
                {
                    _package.CheckCancellation();
                    var shape = ResolveDrawing(node, slideNumber, creationId, drawings, targets);
                    var point = ReadPoint(node.Element(ModernReviewNamespace + "pos"), EmuPerPoint) ?? new(0, 0);
                    var anchor = new SlideCommentAnchor(slideId, shape, point);
                    if (shape is { } objectId && visibleShapes.TryGetValue(objectId, out var selected))
                    {
                        var absolute = new SlideCommentPosition(point.X + selected.Bounds.X, point.Y + selected.Bounds.Y);
                        anchor = new(slideId, objectId, SlideComments.ValidPosition(absolute.X) && SlideComments.ValidPosition(absolute.Y)
                            ? absolute : point, SlideComments.Label(selected));
                    }

                    bool copyable = CanCopyModernAnchor(node, slideNumber, creationId, shape.HasValue);
                    if (copyable && node.Element(DrawingCommandNamespace + "txMkLst") is { } textList)
                    {
                        if (shape is { } textId && visibleShapes.TryGetValue(textId, out var textShape) &&
                            drawings[textId].CanAnchorText &&
                            ReadModernTextRange(textList, textShape) is { } range &&
                            _characters + range.Length <= SlideComments.MaximumCharacters)
                            anchor = anchor with { TextRange = range };
                        else copyable = false;
                    }
                    Guid? thread = ReadModernThread(node, anchor, bindings, duplicateIds, out bool complete);
                    limited |= !complete || !copyable;
                    foreach (var range in node.Elements(DrawingCommandNamespace + "txMkLst"))
                    {
                        var target = ResolveDrawingMoniker(range, slideNumber, creationId, drawings, targets);
                        textAnchors.Add(new(thread, target));
                    }
                }
                if (limited) ModernLimited(part, slideId);
            }
            else ModernLimited(part, slideId);

            _modernPages.Add(slideId, new(part, relationship, slideNumber, creationId, editable, prune, drawings.ToImmutable(),
                bindings.ToImmutable(), textAnchors.ToImmutable()));
        }

        private Guid? ReadModernThread(XElement root, SlideCommentAnchor anchor,
            ImmutableDictionary<Guid, PresentationModernCommentBinding>.Builder bindings, HashSet<Guid> duplicateIds, out bool complete)
        {
            complete = false;
            if (ReadId(root, "id") is not { } rootId || _threads.Count >= SlideComments.MaximumThreads) return null;
            Guid threadId = _package.Identity(PresentationReviewIdentity.ModernKey(anchor.SlideId, rootId, "thread"));
            if (_ids.Contains(threadId)) return null;
            var replyLists = root.Elements(ModernReviewNamespace + "replyLst").Take(2).ToArray();
            var replyList = replyLists.FirstOrDefault();
            int replyCount = replyList?.Elements(ModernReviewNamespace + "reply").Take(SlideComments.MaximumThreadMessages).Count() ?? 0;
            bool update = replyLists.Length <= 1 && replyCount < SlideComments.MaximumThreadMessages && !duplicateIds.Contains(rootId);
            bool delete = replyList is null || HasOnlyAttributes(replyList) && replyList.Nodes().All(item =>
                item is XElement element && element.Name == ModernReviewNamespace + "reply" ||
                item is XText text && string.IsNullOrWhiteSpace(text.Value));
            var messages = ImmutableArray.CreateBuilder<SlideCommentMessage>();
            var byNative = new Dictionary<Guid, Guid>();
            var messageIds = new HashSet<Guid>();
            int characters = anchor.TextRange?.Length ?? 0;
            foreach (var node in new[] { root }.Concat(replyList?.Elements(ModernReviewNamespace + "reply").Take(SlideComments.MaximumThreadMessages - 1) ?? []))
            {
                if (ReadId(node, "id") is not { } nativeId)
                {
                    if (node == root) return null;
                    update = false;
                    continue;
                }
                var authorId = ReadId(node, "authorId");
                var author = authorId is { } id ? _modernAuthors.Authors.GetValueOrDefault(id) : null;
                var created = ReadDate(Attr(node, "created"), null);
                string body = string.Join('\n', node.Element(ModernReviewNamespace + "txBody")?.Elements(A + "p").Select(PrintParagraph) ?? []);
                Guid? parent = null;
                if (node != root)
                {
                    Guid nativeParent = _package.TryStoredIdentity(PresentationReviewIdentity.ModernKey(anchor.SlideId, nativeId, "parent"),
                        out var storedParent) ? storedParent : rootId;
                    if (byNative.TryGetValue(nativeParent, out var known)) parent = known;
                    else
                    {
                        update = false;
                        parent = byNative[rootId];
                    }
                }
                Guid messageId = _package.Identity(PresentationReviewIdentity.ModernKey(anchor.SlideId, nativeId, "message"));
                bool undated = _package.TryStoredIdentity(PresentationReviewIdentity.ModernKey(anchor.SlideId, nativeId, "undated"),
                    out var marker) && marker == nativeId;
                var message = new SlideCommentMessage(messageId, author?.Name ?? "未知作者", body, undated ? null : created,
                    author?.Initials ?? "", parent);
                int size = message.Author.Length + message.Body.Length + message.Initials.Length;
                if (!SlideComments.ValidMessage(message) || messageId == threadId || _ids.Contains(messageId) ||
                    _messages + messages.Count >= SlideComments.MaximumMessages || _characters + characters + size > SlideComments.MaximumCharacters ||
                    byNative.ContainsKey(nativeId) || !messageIds.Add(messageId))
                {
                    if (node == root) return null;
                    update = false;
                    continue;
                }
                byNative.Add(nativeId, messageId);
                update &= author is not null && created.HasValue && !duplicateIds.Contains(nativeId) &&
                    Attr(node, "status") is null or "active" or "resolved" or "closed";
                delete &= CanRemoveModernComment(node, node == root);
                characters += size;
                messages.Add(message);
            }
            _messages += messages.Count;
            _characters += characters;
            _ids.Add(threadId);
            foreach (var message in messages) _ids.Add(message.Id);
            _threads.Add((null, new(threadId, anchor, messages.ToImmutable(), Attr(root, "status") is "resolved" or "closed")));
            complete = update && delete;
            bindings.Add(threadId, new(rootId, update, update && delete, byNative.ToImmutableDictionary(item => item.Value, item => item.Key)));
            return threadId;
        }

        private void ModernLimited(string part, Guid? slide = null)
        {
            var notice = Loss("PPT-MODERN-COMMENTS", part, "部分现代批注的作者、锚点、任务或扩展仅随原 PPTX 保留。");
            _notices.Add(slide is { } id ? notice with { Targets = [new(id)] } : notice);
        }
    }

    private static uint? ModernSlideCreationId(XElement slide)
    {
        var creation = Child(slide, "cSld")?.Element(slide.Name.Namespace + "extLst")?.Descendants(SectionNamespace + "creationId").FirstOrDefault();
        return TryUInt(creation, "val", out uint id) ? id : null;
    }

    private static Guid? ResolveDrawing(XElement root, uint slideNumber, uint? creationId,
        IReadOnlyDictionary<Guid, PresentationModernDrawingAnchor> drawings, IReadOnlyDictionary<uint, Guid> targets)
    {
        var moniker = root.Elements().FirstOrDefault(item => item.Name == DrawingCommandNamespace + "deMkLst" ||
            item.Name == DrawingCommandNamespace + "txMkLst");
        return moniker is null ? null : ResolveDrawingMoniker(moniker, slideNumber, creationId, drawings, targets);
    }

    private static Guid? ResolveDrawingMoniker(XElement moniker, uint slideNumber, uint? creationId,
        IReadOnlyDictionary<Guid, PresentationModernDrawingAnchor> drawings, IReadOnlyDictionary<uint, Guid> targets)
    {
        var page = moniker.Element(PresentationCommandNamespace + "sldMk");
        var item = moniker.Elements().FirstOrDefault(element => element.Name.Namespace == DrawingCommandNamespace &&
            element.Name.LocalName is "spMk" or "grpSpMk" or "graphicFrameMk" or "cxnSpMk" or "picMk" or "inkMk");
        if (slideNumber == 0 || !TryUInt(page, "sldId", out uint number) || number != slideNumber ||
            TryUInt(page, "cId", out uint created) && creationId.HasValue && created != creationId.Value || item is null ||
            !TryUInt(item, "id", out uint target) || !targets.TryGetValue(target, out Guid id) || !drawings.TryGetValue(id, out var drawing) ||
            item.Name.LocalName != drawing.Moniker || ReadModernGuid((string?)item.Attribute("creationId")) is { } key && key != drawing.CreationId)
            return null;
        return id;
    }

    private static string? ModernDrawingMoniker(string element) => element switch
    {
        "sp" => "spMk", "grpSp" => "grpSpMk", "graphicFrame" => "graphicFrameMk", "cxnSp" => "cxnSpMk", "pic" => "picMk", _ => null
    };

    private static PresentationModernDrawingAnchor? ModernDrawingAnchor(XElement element, uint id) =>
        ModernDrawingMoniker(element.Name.LocalName) is { } moniker ? new(id, moniker,
            ReadModernGuid((string?)SlideNonVisualProperties(element)?.Descendants(DrawingCreationNamespace + "creationId").FirstOrDefault()?.Attribute("id"))) : null;

    private static IEnumerable<XElement> ModernAnchorNodes(XElement node) => node.Elements().Where(item =>
        item.Name == PresentationCommandNamespace + "sldMkLst" || item.Name == DrawingCommandNamespace + "deMkLst" ||
        item.Name == DrawingCommandNamespace + "txMkLst" || item.Name == ModernReviewNamespace + "unknownAnchor");

    private static bool CanCopyModernAnchor(XElement node, uint number, uint? creation, bool hasDrawing)
    {
        var anchors = ModernAnchorNodes(node).Take(2).ToArray();
        if (anchors.Length == 0) return !hasDrawing;
        if (anchors is not [var anchor] || !HasOnlyAttributes(anchor) || !HasOnlyModernMarkerContent(anchor)) return false;
        bool text = hasDrawing && anchor.Name == DrawingCommandNamespace + "txMkLst";
        if (!text && anchor.Name != (hasDrawing ? DrawingCommandNamespace + "deMkLst" : PresentationCommandNamespace + "sldMkLst")) return false;
        var nodes = anchor.Elements().Take(5).ToArray();
        int prefix = hasDrawing ? 3 : 2;
        if (nodes.Length != (text ? 4 : prefix) || nodes[0].Name != PresentationCommandNamespace + "docMk" ||
            !HasOnlyAttributes(nodes[0]) || nodes[1].Name != PresentationCommandNamespace + "sldMk" ||
            !HasOnlyAttributes(nodes[1], "sldId", "cId") || !TryUInt(nodes[1], "sldId", out var slideId) || slideId != number ||
            nodes[1].Attribute("cId") is not null && (!TryUInt(nodes[1], "cId", out var id) || id != creation) ||
            nodes.Take(prefix).Any(item => item.Nodes().Any()) ||
            text && (nodes[2].Name != DrawingCommandNamespace + "spMk" || !IsModernTextMarker(nodes[3]))) return false;
        return !hasDrawing || HasOnlyAttributes(nodes[2], "id", "creationId") &&
            (nodes[2].Attribute("creationId") is null || ReadModernGuid((string?)nodes[2].Attribute("creationId")).HasValue);
    }

    private static bool HasOnlyModernMarkerContent(XElement element) =>
        element.Nodes().All(child => child is XElement || child is XText text && string.IsNullOrWhiteSpace(text.Value));

    private static bool IsModernTextMarker(XElement marker)
    {
        if (marker.Name != DrawingCommandNamespace + "txMk" || !HasOnlyAttributes(marker, "cp", "len") ||
            !TryUInt(marker, "cp", out var start) || start > int.MaxValue || marker.Attribute("len") is not null &&
            (!TryUInt(marker, "len", out var length) || length > int.MaxValue) || !HasOnlyModernMarkerContent(marker)) return false;
        var children = marker.Elements().Take(2).ToArray();
        return children.Length == 0 || children is [var context] && context.Name == DrawingCommandNamespace + "context" &&
            !context.Nodes().Any() && HasOnlyAttributes(context, "len", "hash") && TryUInt(context, "hash", out _) &&
            (context.Attribute("len") is null || TryUInt(context, "len", out _));
    }

    // Only a one-to-one text projection permits binding a character position. Field display values,
    // equations and alternate drawing content can have a different length in OfficeArt.
    private static bool CanMapModernText(XElement element, SlideObject shape)
    {
        if (element.Name.LocalName != "sp" || Child(element, "txBody") is not { } text ||
            text.Elements().Any(item => item.Name.Namespace != A || item.Name.LocalName is not ("p" or "lstStyle" or "bodyPr"))) return false;
        var paragraphs = text.Elements(A + "p").ToArray();
        if (paragraphs.Any(paragraph => paragraph.Elements().Any(child => child.Name.Namespace != A ||
            child.Name.LocalName is not ("pPr" or "r" or "br" or "endParaRPr") ||
            child.Name == A + "r" && child.Elements(A + "t").Take(2).Count() != 1))) return false;
        return string.Join('\n', paragraphs.Select(p => string.Concat(p.Elements().Select(run =>
            run.Name == A + "br" ? "\n" : run.Element(A + "t")?.Value ?? "")))) == shape.Text;
    }

    private static SlideCommentTextRange? ReadModernTextRange(XElement list, SlideObject shape)
    {
        var marker = list.Element(DrawingCommandNamespace + "txMk");
        if (!TryUInt(marker, "cp", out uint start)) return null;
        TryUInt(marker, "len", out uint length);
        if (TryUInt(marker?.Element(DrawingCommandNamespace + "context"), "len", out uint total) &&
            total != 0 && total != shape.Text.Length) return null;
        return SlideCommentTextRange.Capture(shape, (int)start, (int)length);
    }

    private static bool CanRemoveModernComment(XElement node, bool root)
    {
        var modern = ModernReviewNamespace;
        if (!HasOnlyAttributes(node, "id", "authorId", "status", "created") ||
            node.Nodes().Any(child => child is not XElement && (child is not XText white || !string.IsNullOrWhiteSpace(white.Value)))) return false;
        foreach (var child in node.Elements())
        {
            if (child.Name == modern + "txBody" && child.Descendants().All(item => item.Name.Namespace == A && item.Name.LocalName != "extLst") &&
                child.DescendantsAndSelf().Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name.Namespace == XNamespace.None ||
                    attribute.Name == XNamespace.Xml + "space")) continue;
            if (child.Name == modern + "extLst" && HasOnlyAttributes(child) && child.Nodes().All(item =>
                item is XText white && string.IsNullOrWhiteSpace(white.Value))) continue;
            if (root && child.Name == modern + "replyLst") continue; // Checked independently for every reply.
            if (root && !child.Nodes().Any() && (child.Name == modern + "pos" && HasOnlyAttributes(child, "x", "y") ||
                child.Name == modern + "unknownAnchor" && HasOnlyAttributes(child))) continue;
            if (root && (child.Name == PresentationCommandNamespace + "sldMkLst" ||
                child.Name == DrawingCommandNamespace + "deMkLst" || child.Name == DrawingCommandNamespace + "txMkLst") &&
                HasOnlyAttributes(child) && child.Nodes().All(item => item is XText text && string.IsNullOrWhiteSpace(text.Value) ||
                    item is XElement marker && (IsModernTextMarker(marker) || !marker.Nodes().Any() && (
                        marker.Name == PresentationCommandNamespace + "docMk" && HasOnlyAttributes(marker) ||
                        marker.Name == PresentationCommandNamespace + "sldMk" && HasOnlyAttributes(marker, "sldId", "cId") ||
                        marker.Name.Namespace == DrawingCommandNamespace &&
                        marker.Name.LocalName is "spMk" or "grpSpMk" or "graphicFrameMk" or "cxnSpMk" or "picMk" &&
                        HasOnlyAttributes(marker, "id", "creationId"))))) continue;
            return false;
        }
        return true;
    }

    private static IEnumerable<XElement> ModernCommentExtensions(XElement slide) => slide.Elements(slide.Name.Namespace + "extLst")
        .Elements(slide.Name.Namespace + "ext").Where(item => string.Equals(Attr(item, "uri"), ModernCommentsExtension, StringComparison.OrdinalIgnoreCase));

    private static Guid? ReadModernGuid(string? value) => Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
    private static string ModernCommentGuid(Guid id) => id.ToString("B").ToUpperInvariant();
}
