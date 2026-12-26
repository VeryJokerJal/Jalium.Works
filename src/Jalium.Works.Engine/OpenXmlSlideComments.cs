using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace ReviewNamespace = "urn:jalium:works:presentation:review:1";
    private const string ReviewExtension = "{BC45031C-2687-4E99-9F63-D4E501D953A8}";
    private static readonly XNamespace ClassicThreadNamespace = "http://schemas.microsoft.com/office/powerpoint/2012/main";
    private const string ClassicThreadExtension = "{C676402C-5697-4E1C-873F-D02D1690AC5C}";
    private const string ModernReviewRelationship = "http://schemas.microsoft.com/office/2018/10/relationships/";

    private sealed partial class PresentationCommentReader
    {
        private readonly PackageReader _package;
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices;
        private readonly Dictionary<uint, PresentationCommentAuthor> _authors = [];
        private readonly Dictionary<uint, uint> _usedIndices = [];
        private readonly Dictionary<Guid, PresentationReviewPageSource> _pages = [];
        private readonly List<(int? Order, SlideCommentThread Thread)> _threads = [];
        private readonly HashSet<Guid> _ids = [];
        private readonly string? _authorsPart;
        private readonly bool _canWriteAuthors;
        private int _messages, _characters;

        internal PresentationCommentReader(PackageReader package, string presentationPart, ImmutableArray<CompatibilityNotice>.Builder notices)
        {
            _package = package;
            _notices = notices;
            _modernAuthors = ReadModernAuthors(presentationPart);
            _authorsPart = package.Related(presentationPart, "commentAuthors");
            int authorRelationships = package.RelationshipCount(presentationPart, "commentAuthors");
            if (_authorsPart is not { } path)
            {
                _canWriteAuthors = authorRelationships == 0;
                return;
            }
            if (package.TryXml(path) is not { } root || !ClassicPart(root, "cmAuthorLst"))
            {
                Limited(path);
                return;
            }
            bool limited = false;
            foreach (var item in root.Elements(root.Name.Namespace + "cmAuthor"))
            {
                package.CheckCancellation();
                string name = Attr(item, "name") ?? "";
                string initials = Attr(item, "initials") ?? "";
                uint last = TryUInt(item, "lastIdx", out uint index) ? index : 0;
                if (_authors.Count >= SlideComments.MaximumMessages || !TryUInt(item, "id", out uint id) || string.IsNullOrWhiteSpace(name) ||
                    !SlideComments.ValidText(name, SlideComments.MaximumAuthor) || !SlideComments.ValidText(initials, SlideComments.MaximumInitials) ||
                    !_authors.TryAdd(id, new(id, name, initials, last))) limited = true;
            }
            _canWriteAuthors = !limited && authorRelationships == 1;
            if (limited) Limited(path);
        }

        private sealed record Row(XElement Node, string FallbackKey, PresentationCommentKey? Key, XElement? Metadata,
            Guid Thread, Guid Message, Guid? Reply, PresentationCommentKey? NativeParent, int? TimeZoneBias, bool Opaque, bool CanResolve);

        private void ReadClassic(string slidePart, Guid slideId)
        {
            string? path = _package.Related(slidePart, "comments");
            bool editable = _package.RelationshipCount(slidePart, "comments") == (path is null ? 0 : 1);
            if (path is null)
            {
                _pages.Add(slideId, new(null, editable, editable, editable ? null : slidePart,
                    ImmutableDictionary<Guid, PresentationCommentBinding>.Empty));
                return;
            }
            var root = _package.TryXml(path);
            if (root is null || !ClassicPart(root, "cmLst"))
            {
                Limited(path);
                _pages.Add(slideId, new(path, false, false, path, ImmutableDictionary<Guid, PresentationCommentBinding>.Empty));
                return;
            }

            editable &= _package.IsExclusivelyRelated(path);
            var rows = new List<Row>();
            var native = new Dictionary<PresentationCommentKey, int>();
            var ids = new Dictionary<Guid, int>();
            bool complete = true, limited = false;
            foreach (var comment in root.Elements(root.Name.Namespace + "cm"))
            {
                _package.CheckCancellation();
                var key = ReadPresentationCommentKey(comment);
                if (key is { } used) _usedIndices[used.Author] = Math.Max(_usedIndices.GetValueOrDefault(used.Author), used.Index);
                if (rows.Count >= SlideComments.MaximumMessages - _messages)
                {
                    complete = false;
                    editable = false;
                    continue;
                }
                if (key is { } indexed)
                {
                    if (!native.TryAdd(indexed, rows.Count))
                    {
                        native[indexed] = -1;
                        complete = false;
                    }
                }
                else complete = false;

                var extensions = Items(Child(comment, "extLst"), "ext").ToArray();
                var privateExtensions = extensions.Where(item => string.Equals(Attr(item, "uri"), ReviewExtension, StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
                var metadata = privateExtensions.FirstOrDefault()?.Element(ReviewNamespace + "comment");
                var threading = extensions.FirstOrDefault(item => string.Equals(Attr(item, "uri"), ClassicThreadExtension, StringComparison.OrdinalIgnoreCase))
                    ?.Element(ClassicThreadNamespace + "threadingInfo");
                var parent = threading?.Element(ClassicThreadNamespace + "parentCm");
                PresentationCommentKey? nativeParent = parent is null ? null : ReadPresentationCommentKey(parent);
                int? bias = int.TryParse(Attr(threading, "timeZoneBias"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) &&
                    minutes is >= -840 and <= 840 ? minutes : null;
                bool opaque = parent is not null && nativeParent is null ||
                    Attr(threading, "timeZoneBias") is not null && !bias.HasValue ||
                    !HasOnlyAttributes(comment, "authorId", "idx", "dt") ||
                    HasUnmodeledCommentMarkup(comment) ||
                    extensions.Any(item => !KnownExtension(item, metadata, threading, parent));
                limited |= opaque;
                string fallback = $"ppt-review:{slidePart}:{rows.Count}";
                Guid thread = Identity(metadata, "thread", key, fallback, true);
                Guid message = Identity(metadata, "message", key, fallback, false);
                if (!ids.TryAdd(message, rows.Count)) ids[message] = -1;
                bool canResolve = comment.Elements(root.Name.Namespace + "extLst").Take(2).Count() < 2 &&
                    (privateExtensions.Length == 0 || privateExtensions is [var extension] && metadata is not null &&
                        extension.Elements(ReviewNamespace + "comment").Take(2).Count() == 1);
                rows.Add(new(comment, fallback, key, metadata, thread, message, ReadId(metadata, "reply"), nativeParent, bias, opaque, canResolve));
            }

            var children = rows.Select(_ => new List<int>()).ToArray();
            var parents = new int[rows.Count];
            var queue = new PriorityQueue<int, int>();
            for (int index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                int parent = row.NativeParent is { } parentKey ? native.GetValueOrDefault(parentKey, -1)
                    : row.Reply is { } reply ? ids.GetValueOrDefault(reply, -1) : -1;
                if (parent < 0)
                {
                    if (row.NativeParent.HasValue || row.Reply.HasValue ||
                        row.Opaque && row.Node.Descendants(ClassicThreadNamespace + "parentCm").Any()) complete = false;
                    queue.Enqueue(index, index);
                }
                else children[parent].Add(index);
                parents[index] = parent;
            }
            var visit = new List<int>(rows.Count);
            while (queue.TryDequeue(out int index, out _))
            {
                visit.Add(index);
                foreach (int child in children[index]) queue.Enqueue(child, child);
            }
            if (visit.Count != rows.Count)
            {
                complete = false;
                var visited = visit.ToHashSet();
                visit.AddRange(Enumerable.Range(0, rows.Count).Where(index => !visited.Contains(index)));
            }

            var groups = new Dictionary<Guid, int>();
            var bindings = ImmutableDictionary.CreateBuilder<Guid, PresentationCommentBinding>();
            var threadsByMessage = new Dictionary<Guid, Guid>();
            foreach (int index in visit)
            {
                _package.CheckCancellation();
                var row = rows[index];
                var comment = row.Node;
                string body = Child(comment, "text")?.Value ?? "";
                if (_messages >= SlideComments.MaximumMessages || body.Length > SlideComments.MaximumBody)
                {
                    complete = false;
                    continue;
                }
                var author = ("未知作者", "");
                if (row.Key is { } own && _authors.TryGetValue(own.Author, out var found))
                    author = (found.Name, found.Initials);
                else complete = false;
                string? date = Attr(comment, "dt");
                DateTimeOffset? when = ReadDate(date, row.TimeZoneBias);
                complete &= date is null || when is not null;
                var position = Child(comment, "pos");
                var nativePoint = ReadPoint(position, EmuPerPoint);
                complete &= nativePoint is not null;
                var metadata = row.Metadata;
                Guid threadId = row.Thread;
                Guid messageId = row.Message;
                int parent = parents[index];
                Guid? reply = null;
                if (parent >= 0 && threadsByMessage.TryGetValue(rows[parent].Message, out Guid parentThread))
                {
                    reply = rows[parent].Message;
                    threadId = parentThread;
                }
                else if (row.NativeParent.HasValue || row.Reply.HasValue) complete = false;
                int characterCount = author.Item1.Length + author.Item2.Length + body.Length;
                if (_characters + characterCount > SlideComments.MaximumCharacters)
                {
                    complete = false;
                    continue;
                }
                var message = new SlideCommentMessage(messageId, author.Item1, body, when, author.Item2, reply);
                if (!SlideComments.ValidMessage(message) || _ids.Contains(messageId))
                {
                    complete = false;
                    continue;
                }
                if (reply.HasValue && groups.TryGetValue(threadId, out int slot) &&
                    _threads[slot] is var existing && existing.Thread.Messages.Length < SlideComments.MaximumThreadMessages)
                {
                    _threads[slot] = (existing.Order, existing.Thread with { Messages = existing.Thread.Messages.Add(message) });
                }
                else
                {
                    if (_threads.Count >= SlideComments.MaximumThreads)
                    {
                        complete = false;
                        continue;
                    }
                    if (reply is not null || _ids.Contains(threadId) || threadId == messageId)
                    {
                        complete = false;
                        threadId = _package.Identity(row.FallbackKey + ":fallback");
                        if (_ids.Contains(threadId) || threadId == messageId) continue;
                        message = message with { ReplyTo = null };
                    }
                    var objectId = ReadId(metadata, "object");
                    var fallback = ReadPoint(metadata, 1) ?? nativePoint ?? new(0, 0);
                    string label = Attr(metadata, "label") ?? "";
                    if (!SlideComments.ValidText(label, SlideComments.MaximumLabel)) { complete = false; label = ""; }
                    SlideCommentTextRange? range = null;
                    if (Attr(metadata, "textStart") is not null || Attr(metadata, "textQuote") is not null)
                    {
                        if (objectId.HasValue && TryUInt(metadata, "textStart", out var start) && start <= SlideRichText.MaximumCharacters &&
                            Attr(metadata, "textQuote") is { } quote && new SlideCommentTextRange((int)start, quote) is { IsValid: true } selected &&
                            _characters + characterCount + selected.Length <= SlideComments.MaximumCharacters)
                        {
                            range = selected;
                            characterCount += selected.Length;
                        }
                        else complete = false;
                    }
                    int? order = int.TryParse(Attr(metadata, "order"), NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal) &&
                        ordinal < SlideComments.MaximumThreads ? ordinal : null;
                    bool resolved = Attr(metadata, "resolved") == "1";
                    groups.Add(threadId, _threads.Count);
                    _threads.Add((order, new(threadId, new(slideId, objectId, fallback, label) { TextRange = range }, [message], resolved)));
                    _ids.Add(threadId);
                }
                if (row.Key is { } binding && native[binding] >= 0)
                    bindings.Add(messageId, new(binding, threadId, !row.Opaque,
                        nativePoint is not null && comment.Elements(root.Name.Namespace + "pos").Take(2).Count() == 1, row.CanResolve));
                threadsByMessage.Add(messageId, threadId);
                _ids.Add(messageId);
                _messages++;
                _characters += characterCount;
            }
            if (!complete || limited) Limited(path);
            bool canDelete = complete && _package.RelationshipTypes(path).Count == 0 &&
                root.Attributes().All(attribute => attribute.IsNamespaceDeclaration) &&
                root.Nodes().All(node => node is XElement element && element.Name == root.Name.Namespace + "cm" ||
                    node is XText text && string.IsNullOrWhiteSpace(text.Value));
            _pages.Add(slideId, new(path, editable, editable && canDelete, editable ? null : path, bindings.ToImmutable()));

            Guid Identity(XElement? metadata, string attribute, PresentationCommentKey? key, string fallback, bool thread) =>
                ReadId(metadata, attribute) ?? (key is { } nativeKey &&
                    _package.TryStoredIdentity(PresentationReviewIdentity.Key(slideId, nativeKey, thread), out var authored)
                    ? authored : _package.Identity(fallback + ":" + attribute));
        }

        internal PresentationReviewSource Source() => new(_authorsPart, _canWriteAuthors, _authors.ToImmutableDictionary(),
            _usedIndices.ToImmutableDictionary(), _pages.ToImmutableDictionary(),
            _modernAuthors with { Pages = _modernPages.ToImmutableDictionary(), NativeIds = _modernCommentIds.ToImmutableHashSet() });

        internal ImmutableArray<SlideCommentThread> Result()
        {
            var restored = new Dictionary<Guid, int>();
            foreach (var (key, id) in _package.StoredIdentities(PresentationReviewIdentity.OrderPrefix))
                if (int.TryParse(key.AsSpan(PresentationReviewIdentity.OrderPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int order))
                    restored.TryAdd(id, order);
            return [.. _threads.OrderBy(item => restored.GetValueOrDefault(item.Thread.Id, item.Order ?? int.MaxValue))
                .Select(item => item.Thread)];
        }

        private static bool KnownExtension(XElement extension, XElement? metadata, XElement? threading, XElement? parent)
        {
            if (!HasOnlyAttributes(extension, "uri") || extension.Elements().Take(2).ToArray() is not [var only]) return false;
            if (only == metadata)
                return !only.HasElements && HasOnlyAttributes(only, "thread", "message", "reply", "x", "y", "order", "object", "label",
                    "textStart", "textQuote", "resolved");
            return only == threading && HasOnlyAttributes(only, "timeZoneBias") && only.Elements().All(element =>
                element == parent && !element.HasElements && HasOnlyAttributes(element, "authorId", "idx"));
        }

        private static bool HasUnmodeledCommentMarkup(XElement comment)
        {
            var ns = comment.Name.Namespace;
            var position = comment.Elements(ns + "pos").Take(2).ToArray();
            var text = comment.Elements(ns + "text").Take(2).ToArray();
            return position is not [var point] || !HasOnlyAttributes(point, "x", "y") ||
                point.Nodes().Any(node => node is not XText whitespace || !string.IsNullOrWhiteSpace(whitespace.Value)) ||
                text is not [var body] || body.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != XNamespace.Xml + "space") ||
                body.Nodes().Any(node => node is not XText) || comment.Elements(ns + "extLst").Take(2).Count() > 1 ||
                comment.Elements().Any(item => item.Name.Namespace != ns || item.Name.LocalName is not ("pos" or "text" or "extLst"));
        }

        private static DateTimeOffset? ReadDate(string? date, int? bias)
        {
            if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) return null;
            if (bias is not { } minutes || date is null || date.Length <= 10 || date.AsSpan(10).IndexOfAny("+-Zz".AsSpan()) >= 0) return time;
            try { return new DateTimeOffset(time.DateTime, TimeSpan.FromMinutes(-minutes)); }
            catch (ArgumentException) { return null; }
        }

        private void Limited(string part) => _notices.Add(Loss("PPT-COMMENT-DETAIL", part,
            "部分经典批注的作者、格式、扩展或超出预算的数据仅随原 PPTX 保留。"));

        private static bool ClassicPart(XElement root, string name) => root.Name.LocalName == name &&
            (root.Name.Namespace == P || root.Name.NamespaceName == "http://purl.oclc.org/ooxml/presentationml/main");

        private static Guid? ReadId(XElement? element, string attribute) =>
            Guid.TryParse(Attr(element, attribute), out Guid id) && id != Guid.Empty ? id : null;

        internal static SlideCommentPosition? ReadPoint(XElement? element, double scale)
        {
            if (!double.TryParse(Attr(element, "x"), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                !double.TryParse(Attr(element, "y"), NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
                !SlideComments.ValidPosition(x /= scale) || !SlideComments.ValidPosition(y /= scale))
                return null;
            return new(x, y);
        }
    }

    private static bool TryUInt(XElement? element, string attribute, out uint value) =>
        uint.TryParse(Attr(element, attribute), NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static PresentationCommentKey? ReadPresentationCommentKey(XElement element) =>
        TryUInt(element, "authorId", out uint author) && TryUInt(element, "idx", out uint index) && index != 0 ? new(author, index) : null;

    private static XElement WritePresentationComment(XNamespace ns, PresentationCommentKey key, SlideCommentThread thread,
        SlideCommentMessage message, PresentationCommentKey? parent, SlideCommentPosition position, int? order = null)
    {
        var metadata = new XElement(ReviewNamespace + "comment", new XAttribute("thread", thread.Id), new XAttribute("message", message.Id));
        if (message.ReplyTo is { } reply)
            metadata.SetAttributeValue("reply", reply);
        else
        {
            metadata.SetAttributeValue("x", thread.Anchor.OriginalPosition.X);
            metadata.SetAttributeValue("y", thread.Anchor.OriginalPosition.Y);
            if (order.HasValue) metadata.SetAttributeValue("order", order.Value);
            if (thread.Anchor.ObjectId is { } target) metadata.SetAttributeValue("object", target);
            if (thread.Anchor.ObjectLabel.Length > 0) metadata.SetAttributeValue("label", thread.Anchor.ObjectLabel);
            if (thread.Anchor.TextRange is { } range)
            {
                metadata.SetAttributeValue("textStart", range.Start);
                metadata.SetAttributeValue("textQuote", range.Quote);
            }
            if (thread.Resolved) metadata.SetAttributeValue("resolved", 1);
        }
        return new XElement(ns + "cm", new XAttribute("authorId", key.Author),
            message.CreatedAt is { } at ? new XAttribute("dt", at.ToString("o", CultureInfo.InvariantCulture)) : null,
            new XAttribute("idx", key.Index),
            new XElement(ns + "pos", new XAttribute("x", Emu(position.X)), new XAttribute("y", Emu(position.Y))),
            new XElement(ns + "text", message.Body),
            new XElement(ns + "extLst",
                new XElement(ns + "ext", new XAttribute("uri", ReviewExtension), metadata),
                parent is { } replyTo ? new XElement(ns + "ext", new XAttribute("uri", ClassicThreadExtension),
                    new XElement(ClassicThreadNamespace + "threadingInfo",
                        new XElement(ClassicThreadNamespace + "parentCm", new XAttribute("authorId", replyTo.Author),
                            new XAttribute("idx", replyTo.Index)))) : null));
    }

    private sealed class PresentationCommentWriter(PresentationDocument deck)
    {
        private sealed record CommentAuthor(int Id, string Name, string Initials)
        {
            internal int Count { get; set; }
        }

        private readonly Dictionary<(string Name, string Initials), CommentAuthor> _authors = [];
        private readonly ILookup<Guid, (SlideCommentThread Thread, int Order)> _threads = deck.CommentThreads
            .Select((thread, order) => (Thread: thread, Order: order)).ToLookup(item => item.Thread.Anchor.SlideId);

        internal string? WriteSlide(PackageWriter package, Slide slide, int number, List<(string Id, string Type, string Target)> relations)
        {
            if (!_threads.Contains(slide.Id)) return null;
            string file = $"comments/comment{number}.xml";
            var shapes = SlideObjectTree.Project(slide.Objects, includeGroups: true).ToDictionary(item => item.Id);
            var list = new XElement(P + "cmLst", new XAttribute(XNamespace.Xmlns + "p", P),
                new XAttribute(XNamespace.Xmlns + "jr", ReviewNamespace));
            foreach (var (thread, order) in _threads[slide.Id])
            {
                var original = thread.Anchor.OriginalPosition;
                var position = thread.Anchor.ObjectId is { } id && shapes.TryGetValue(id, out var shape)
                    ? SlideComments.Position(deck, shape) : original;
                var messages = new Dictionary<Guid, PresentationCommentKey>();
                foreach (var message in thread.Messages)
                {
                    var key = (message.Author, message.Initials);
                    if (!_authors.TryGetValue(key, out var author))
                        _authors.Add(key, author = new(_authors.Count, message.Author, message.Initials));
                    var native = new PresentationCommentKey((uint)author.Id, (uint)++author.Count);
                    list.Add(WritePresentationComment(P, native, thread, message, message.ReplyTo is { } reply ? messages[reply] : null,
                        position, order));
                    messages.Add(message.Id, native);
                }
            }
            package.Add("ppt/" + file, list, DeckMime + "comments+xml");
            relations.Add(("rIdComments", "comments", "../" + file));
            return "ppt/" + file;
        }

        internal void WriteAuthors(PackageWriter package, List<(string Id, string Type, string Target)> relations)
        {
            if (_authors.Count == 0) return;
            package.Add("ppt/commentAuthors.xml", new XElement(P + "cmAuthorLst", new XAttribute(XNamespace.Xmlns + "p", P),
                _authors.Values.OrderBy(author => author.Id).Select(author => new XElement(P + "cmAuthor",
                    new XAttribute("id", author.Id), new XAttribute("name", author.Name), new XAttribute("initials", author.Initials),
                    new XAttribute("lastIdx", author.Count), new XAttribute("clrIdx", author.Id % 8)))), DeckMime + "commentAuthors+xml");
            relations.Add(("rIdCommentAuthors", "commentAuthors", "commentAuthors.xml"));
        }
    }
}
