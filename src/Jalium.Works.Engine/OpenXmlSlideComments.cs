using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace ReviewNamespace = "urn:jalium:works:presentation:review:1";
    private const string ReviewExtension = "{BC45031C-2687-4E99-9F63-D4E501D953A8}";
    private const string ModernReviewRelationship = "http://schemas.microsoft.com/office/2018/10/relationships/";

    private sealed class PresentationCommentReader
    {
        private readonly PackageReader _package;
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices;
        private readonly Dictionary<uint, (string Name, string Initials)> _authors = [];
        private readonly List<(int? Order, SlideCommentThread Thread)> _threads = [];
        private readonly HashSet<Guid> _ids = [];
        private int _messages, _characters;

        internal PresentationCommentReader(PackageReader package, string presentationPart, ImmutableArray<CompatibilityNotice>.Builder notices)
        {
            _package = package;
            _notices = notices;
            if (package.Related(presentationPart, ModernReviewRelationship + "authors") is not null)
                Modern(presentationPart);
            if (package.Related(presentationPart, "commentAuthors") is not { } path) return;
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
                if (_authors.Count >= SlideComments.MaximumMessages || !TryUInt(item, "id", out uint id) || string.IsNullOrWhiteSpace(name) ||
                    !SlideComments.ValidText(name, SlideComments.MaximumAuthor) || !SlideComments.ValidText(initials, SlideComments.MaximumInitials) ||
                    !_authors.TryAdd(id, (name, initials))) limited = true;
            }
            if (limited) Limited(path);
        }

        internal void Read(string slidePart, Guid slideId)
        {
            if (_package.Related(slidePart, ModernReviewRelationship + "comments") is not null)
                Modern(slidePart);
            if (_package.Related(slidePart, "comments") is not { } path) return;
            var root = _package.TryXml(path);
            if (root is null || !ClassicPart(root, "cmLst"))
            {
                Limited(path);
                return;
            }
            var groups = new Dictionary<Guid, int>();
            int ordinal = 0;
            bool limited = false;
            foreach (var comment in root.Elements(root.Name.Namespace + "cm"))
            {
                _package.CheckCancellation();
                string key = $"ppt-review:{slidePart}:{ordinal++}";
                string body = Child(comment, "text")?.Value ?? "";
                if (_messages >= SlideComments.MaximumMessages || body.Length > SlideComments.MaximumBody)
                {
                    limited = true;
                    continue;
                }
                var author = ("未知作者", "");
                if (TryUInt(comment, "authorId", out uint authorId) && _authors.TryGetValue(authorId, out var found))
                    author = found;
                else
                    limited = true;
                string? date = Attr(comment, "dt");
                DateTimeOffset? when = DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                    ? time : null;
                limited |= date is not null && when is null;
                var position = Child(comment, "pos");
                var nativePoint = ReadPoint(position, EmuPerPoint);
                limited |= nativePoint is null;
                var extensions = Child(comment, "extLst");
                var metadata = Items(extensions, "ext").FirstOrDefault(item => Attr(item, "uri") == ReviewExtension)?
                    .Element(ReviewNamespace + "comment");
                limited |= Items(extensions, "ext").Any(item => Attr(item, "uri") != ReviewExtension);
                Guid threadId = ReadId(metadata, "thread") ?? _package.Identity(key + ":thread");
                Guid messageId = ReadId(metadata, "message") ?? _package.Identity(key + ":message");
                Guid? reply = ReadId(metadata, "reply");
                int characterCount = author.Item1.Length + author.Item2.Length + body.Length;
                if (_characters + characterCount > SlideComments.MaximumCharacters)
                {
                    limited = true;
                    continue;
                }
                var message = new SlideCommentMessage(messageId, author.Item1, body, when, author.Item2, reply);
                if (!SlideComments.ValidMessage(message) || _ids.Contains(messageId))
                {
                    limited = true;
                    continue;
                }
                if (reply is { } parent && groups.TryGetValue(threadId, out int slot) &&
                    _threads[slot] is var existing && existing.Thread.Messages.Length < SlideComments.MaximumThreadMessages &&
                    existing.Thread.Messages.Any(item => item.Id == parent))
                {
                    _threads[slot] = (existing.Order, existing.Thread with { Messages = existing.Thread.Messages.Add(message) });
                }
                else
                {
                    if (_threads.Count >= SlideComments.MaximumThreads)
                    {
                        limited = true;
                        continue;
                    }
                    if (reply is not null || _ids.Contains(threadId) || threadId == messageId)
                    {
                        limited = true;
                        threadId = _package.Identity(key + ":fallback");
                        if (_ids.Contains(threadId) || threadId == messageId) continue;
                        message = message with { ReplyTo = null };
                    }
                    var objectId = ReadId(metadata, "object");
                    var fallback = ReadPoint(metadata, 1) ?? nativePoint ?? new(0, 0);
                    string label = Attr(metadata, "label") ?? "";
                    if (!SlideComments.ValidText(label, SlideComments.MaximumLabel)) { limited = true; label = ""; }
                    int? order = int.TryParse(Attr(metadata, "order"), NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                        index < SlideComments.MaximumThreads ? index : null;
                    bool resolved = Attr(metadata, "resolved") == "1";
                    groups.Add(threadId, _threads.Count);
                    _threads.Add((order, new(threadId, new(slideId, objectId, fallback, label), [message], resolved)));
                    _ids.Add(threadId);
                }
                _ids.Add(messageId);
                _messages++;
                _characters += characterCount;
            }
            if (limited) Limited(path);
        }

        internal ImmutableArray<SlideCommentThread> Result() => _threads.OrderBy(item => item.Order ?? int.MaxValue)
            .Select(item => item.Thread).ToImmutableArray();

        private void Limited(string part) => _notices.Add(Loss("PPT-COMMENT-DETAIL", part,
            "部分经典批注的作者、格式、扩展或超出预算的数据仅随原 PPTX 保留。"));

        private void Modern(string part) => _notices.Add(Loss("PPT-MODERN-COMMENTS", part,
            "现代 PowerPoint 批注、对象标记和协作元数据随未改动的原 PPTX 保留。编辑副本使用支持的经典批注。"));

        private static bool TryUInt(XElement? element, string attribute, out uint value) =>
            uint.TryParse(Attr(element, attribute), NumberStyles.None, CultureInfo.InvariantCulture, out value);

        private static bool ClassicPart(XElement root, string name) => root.Name.LocalName == name &&
            (root.Name.Namespace == P || root.Name.NamespaceName == "http://purl.oclc.org/ooxml/presentationml/main");

        private static Guid? ReadId(XElement? element, string attribute) =>
            Guid.TryParse(Attr(element, attribute), out Guid id) && id != Guid.Empty ? id : null;

        private static SlideCommentPosition? ReadPoint(XElement? element, double scale)
        {
            if (!double.TryParse(Attr(element, "x"), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                !double.TryParse(Attr(element, "y"), NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
                !SlideComments.ValidPosition(x /= scale) || !SlideComments.ValidPosition(y /= scale))
                return null;
            return new(x, y);
        }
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
                foreach (var message in thread.Messages)
                {
                    var key = (message.Author, message.Initials);
                    if (!_authors.TryGetValue(key, out var author))
                        _authors.Add(key, author = new(_authors.Count, message.Author, message.Initials));
                    var metadata = new XElement(ReviewNamespace + "comment", new XAttribute("thread", thread.Id),
                        new XAttribute("message", message.Id));
                    if (message.ReplyTo is { } reply)
                        metadata.SetAttributeValue("reply", reply);
                    else
                    {
                        metadata.SetAttributeValue("x", original.X);
                        metadata.SetAttributeValue("y", original.Y);
                        metadata.SetAttributeValue("order", order);
                        if (thread.Anchor.ObjectId is { } target) metadata.SetAttributeValue("object", target);
                        if (thread.Anchor.ObjectLabel.Length > 0) metadata.SetAttributeValue("label", thread.Anchor.ObjectLabel);
                        if (thread.Resolved) metadata.SetAttributeValue("resolved", 1);
                    }
                    list.Add(new XElement(P + "cm", new XAttribute("authorId", author.Id),
                        message.CreatedAt is { } at ? new XAttribute("dt", at.ToString("o", CultureInfo.InvariantCulture)) : null,
                        new XAttribute("idx", ++author.Count),
                        new XElement(P + "pos", new XAttribute("x", Emu(position.X)), new XAttribute("y", Emu(position.Y))),
                        new XElement(P + "text", message.Body),
                        new XElement(P + "extLst", new XElement(P + "ext", new XAttribute("uri", ReviewExtension), metadata))));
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
