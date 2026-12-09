using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string CommentsExRelationship = "http://schemas.microsoft.com/office/2011/relationships/commentsExtended";
    private const string CommentAnchorsRelationship = "https://schemas.jalium.dev/works/relationships/commentAnchors";
    private static readonly XNamespace W14 = "http://schemas.microsoft.com/office/word/2010/wordml";
    private static readonly XNamespace W15 = "http://schemas.microsoft.com/office/word/2012/wordml";
    private static readonly XNamespace WordCompatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private static string CommentKey(string kind, string numericId) => $"comment:{kind}:{numericId}";

    private sealed class WordCommentReader(PackageReader package, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly Dictionary<string, Markers> _marks = new(StringComparer.Ordinal);
        private readonly List<XElement> _pendingBoundaries = [];
        private TextRangePoint? _previousParagraphEnd;
        private bool _reported;

        internal void Boundary(XElement marker)
        {
            if (marker.Name.LocalName == "commentRangeEnd" && _previousParagraphEnd is { } prior)
            {
                string? id = Attr(marker, "id");
                int pending = _pendingBoundaries.FindIndex(start => Attr(start, "id") == id);
                if (pending >= 0)
                {
                    Mark(_pendingBoundaries[pending], prior.ParagraphId, prior.Offset);
                    _pendingBoundaries.RemoveAt(pending);
                }
                Mark(marker, prior.ParagraphId, prior.Offset);
            }
            else if (_pendingBoundaries.Count < TextComments.MaximumMessages * 2)
                _pendingBoundaries.Add(marker);
            else
                Report();
        }

        internal void ParagraphStart(Guid paragraph) => ApplyBoundaries(new(paragraph, 0));

        internal void ParagraphEnd(Guid paragraph, int offset) => _previousParagraphEnd = new(paragraph, offset);

        private void ApplyBoundaries(TextRangePoint point)
        {
            foreach (var boundary in _pendingBoundaries) Mark(boundary, point.ParagraphId, point.Offset);
            _pendingBoundaries.Clear();
        }

        internal void Mark(XElement node, Guid paragraph, int offset)
        {
            if (Attr(node, "id") is not { Length: > 0 and <= 24 } id || _marks.Count >= TextComments.MaximumMessages && !_marks.ContainsKey(id))
            {
                Report();
                return;
            }
            if (!_marks.TryGetValue(id, out var item)) _marks.Add(id, item = new());
            if (Attr(node, "colFirst") is not null || Attr(node, "colLast") is not null)
            {
                item.Ambiguous = true;
                Report();
            }
            var point = new TextRangePoint(paragraph, offset);
            switch (node.Name.LocalName)
            {
                case "commentRangeStart" when item.Start is null: item.Start = point; break;
                case "commentRangeEnd" when item.End is null: item.End = point; break;
                case "commentReference" when item.Reference is null: item.Reference = point; break;
                default: item.Ambiguous = true; Report(); break;
            }
        }

        internal ImmutableArray<TextCommentThread> Complete(TextDocument document)
        {
            if (_previousParagraphEnd is { } point) ApplyBoundaries(point);
            var comments = ReadPart("comments");
            var extensions = ReadPart(CommentsExRelationship);
            var metadata = ReadPart(CommentAnchorsRelationship);
            if (comments is null)
            {
                if (_marks.Count > 0) Report();
                return [];
            }
            var names = extensions?.Elements(W15 + "commentEx").ToLookup(node => (string?)node.Attribute(W15 + "paraId"),
                StringComparer.OrdinalIgnoreCase);
            var byId = new Dictionary<string, NativeComment>(StringComparer.Ordinal);
            var byParagraph = new Dictionary<string, NativeComment?>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in comments.Elements().Where(node => node.Name.LocalName == "comment"))
            {
                package.CheckCancellation();
                if (byId.Count >= TextComments.MaximumMessages || Attr(node, "id") is not { Length: > 0 and <= 24 } id || byId.ContainsKey(id))
                {
                    Report();
                    continue;
                }
                var paraId = node.Elements().LastOrDefault(p => p.Name.LocalName == "p")?.Attribute(W14 + "paraId")?.Value;
                var map = names?[paraId].Take(2).ToArray();
                var ex = map is { Length: 1 } ? map[0] : null;
                if (map is { Length: > 1 }) Report();
                var message = Message(node, id);
                var entry = new NativeComment(id, byId.Count, (string?)ex?.Attribute(W15 + "paraIdParent"),
                    (string?)ex?.Attribute(W15 + "done") is "1" or "true" or "on", message);
                byId.Add(id, entry);
                if (paraId is not null && !byParagraph.TryAdd(paraId, entry)) { byParagraph[paraId] = null; Report(); }
            }
            if (_marks.Keys.Any(id => !byId.ContainsKey(id))) Report();
            var expected = metadata?.Name == Id + "commentAnchors" ? metadata.Elements(Id + "thread").ToLookup(node => (string?)node.Attribute("id")) : null;
            var story = new TextCommentStory(document);
            var roots = new List<NativeComment>();
            var children = new Dictionary<NativeComment, List<NativeComment>>();
            foreach (var native in byId.Values)
            {
                if (native.Parent is { } parent && byParagraph.GetValueOrDefault(parent) is { } container && container != native)
                {
                    if (!children.TryGetValue(container, out var replies)) children.Add(container, replies = []);
                    replies.Add(native);
                }
                else
                {
                    if (native.Parent is not null) Report();
                    roots.Add(native);
                }
            }
            var visited = new HashSet<NativeComment>();
            var rootSet = roots.ToHashSet();
            var threads = ImmutableArray.CreateBuilder<TextCommentThread>();
            foreach (var root in roots.Concat(byId.Values))
            {
                if (!visited.Add(root)) continue;
                if (threads.Count >= TextComments.MaximumThreads) { Report(); break; }
                if (!rootSet.Contains(root)) Report();
                var messages = ImmutableArray.CreateBuilder<TextCommentMessage>();
                messages.Add(root.Message);
                var queue = new PriorityQueue<(NativeComment Reply, Guid Parent), int>();
                QueueReplies(root);
                while (queue.TryDequeue(out var queued, out _))
                {
                    if (!visited.Add(queued.Reply) || messages.Count >= TextComments.MaximumThreadMessages) { Report(); continue; }
                    messages.Add(queued.Reply.Message with { ReplyTo = queued.Parent });
                    QueueReplies(queued.Reply);
                }
                var anchor = Anchor(root.NumericId, story);
                var signature = Signature(root.Message);
                var stored = expected?[root.NumericId].FirstOrDefault(node => (string?)node.Attribute("signature") == signature);
                ImmutableArray<TextCommentStatus> history = [];
                if (stored is not null)
                {
                    anchor = RestoreAnchor(stored, anchor);
                    history = History(stored, root.Resolved);
                }
                threads.Add(new TextCommentThread(package.Identity(CommentKey("thread", root.NumericId)), anchor, messages.ToImmutable(), root.Resolved)
                {
                    History = history
                });

                void QueueReplies(NativeComment parent)
                {
                    if (children.TryGetValue(parent, out var replies))
                        foreach (var reply in replies) queue.Enqueue((reply, parent.Message.Id), reply.OriginalOrder);
                }
            }
            return threads.ToImmutable();
        }

        private XElement? ReadPart(string relationship) => package.Related(part, relationship) is { } target ? package.TryXml(target) : null;

        private TextCommentAnchor Anchor(string numericId, TextCommentStory story)
        {
            if (!_marks.TryGetValue(numericId, out var marks)) return new(Guid.Empty, 0, 0, "", TextCommentAnchorState.Unmapped);
            if (!marks.Ambiguous && marks.Reference is { } reference && story.Contains(reference, reference))
            {
                if (marks.Start is { } start && marks.End is { } end)
                {
                    if (story.CreateAnchor(start, end) is { } range) return range;
                }
                else
                {
                    var point = marks.Start ?? marks.End ?? reference;
                    if (story.CreateAnchor(point, point) is { } single) return single;
                }
            }
            var original = marks.Start ?? marks.Reference ?? marks.End;
            Report();
            return new(original?.ParagraphId ?? Guid.Empty, original?.Offset ?? 0, 0, "", TextCommentAnchorState.Unmapped);
        }

        private TextCommentMessage Message(XElement comment, string id)
        {
            var visible = new StringBuilder();
            var nativeMentions = new List<TextCommentMention>();
            foreach (var paragraph in comment.Elements().Where(node => node.Name.LocalName == "p"))
            {
                if (visible.Length is > 0 and < TextComments.MaximumBodyLength) visible.Append('\n');
                var fields = new WordFieldReader(() => visible.Length, _ => Guid.NewGuid(), Report);
                foreach (var (node, kind) in WordInlines(paragraph, paragraph.Name.Namespace))
                {
                    if (kind == WordInlineEvent.SimpleBegin) { fields.Begin(node, true); continue; }
                    if (kind == WordInlineEvent.SimpleEnd) { fields.End(true); continue; }
                    if (node.Name.LocalName != "r") continue;
                    foreach (var content in node.Elements())
                    {
                        switch (content.Name.LocalName)
                        {
                            case "fldChar": fields.Marker(content); break;
                            case "instrText": fields.Code(content.Value); break;
                            case "t": Append(content.Value); break;
                            case "br" or "cr": Append("\n"); break;
                            case "tab": Append("\t"); break;
                            case "rPr" or "annotationRef": break;
                            default: Report(); break;
                        }
                    }
                }
                foreach (var field in TextFields.Visible(fields.Complete()))
                    if (field.Length > 1 && visible[field.Start] == '@' && MentionAddress(field.Definition.Code) is { } address)
                        nativeMentions.Add(new(field.Start, field.Length, address));

                void Append(string value)
                {
                    if (!fields.Cache(value)) return;
                    int count = Math.Min(value.Length, TextComments.MaximumBodyLength - visible.Length);
                    if (count < value.Length)
                    {
                        Report();
                        if (count > 0 && char.IsHighSurrogate(value[count - 1])) count--;
                    }
                    if (count > 0) visible.Append(value.AsSpan(0, count));
                }
            }
            if (comment.Elements().Any(node => node.Name.LocalName != "p")) Report();
            string body = visible.ToString();
            string author = Attr(comment, "author") ?? "";
            if (string.IsNullOrWhiteSpace(author) || author.Length > TextComments.MaximumAuthorLength || author.Any(char.IsControl))
                author = "未知作者";
            var initials = Attr(comment, "initials") is { Length: <= 32 } value ? value : null;
            DateTimeOffset? date = Date(Attr(comment, "date"));
            int last = 0;
            var located = nativeMentions.OrderBy(item => item.Start).ThenByDescending(item => item.Length).Where(item =>
            {
                if (item.Start < last) return false;
                last = item.Start + item.Length;
                return true;
            }).ToArray();
            var mentions = located.Concat(TextComments.FindMentions(body).Where(candidate => !located.Any(item =>
                candidate.Start < item.Start + item.Length && item.Start < candidate.Start + candidate.Length)))
                .Where(item => TextComments.ValidRange(body, item.Start, item.Length)).OrderBy(item => item.Start).Take(128).ToImmutableArray();
            return new TextCommentMessage(package.Identity(CommentKey("message", id)), author, body, date, initials) { Mentions = mentions };
        }

        private static string? MentionAddress(string code)
        {
            const string Prefix = "HYPERLINK \"mailto:";
            code = code.Trim();
            if (!code.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || !code.EndsWith('"')) return null;
            string value = code[Prefix.Length..^1];
            return TextComments.ValidAddress(value) ? value : null;
        }

        private static TextCommentAnchor RestoreAnchor(XElement metadata, TextCommentAnchor anchor)
        {
            if (!Enum.TryParse<TextCommentAnchorState>((string?)metadata.Attribute("state"), out var state) || !Enum.IsDefined(state) ||
                !Guid.TryParse((string?)metadata.Attribute("paragraph"), out var paragraph) ||
                Integer((string?)metadata.Attribute("start"), -1) is not (>= 0) ||
                metadata.Element(Id + "quote") is not { Value.Length: <= TextComments.MaximumQuoteLength } quote)
                return anchor;
            int start = Integer((string?)metadata.Attribute("start"), -1);
            int length = Integer((string?)metadata.Attribute("length"), -1);
            TextRangePoint? end = null;
            if (metadata.Attribute("endParagraph") is not null || metadata.Attribute("endOffset") is not null)
            {
                int offset = Integer((string?)metadata.Attribute("endOffset"), -1);
                if (!Guid.TryParse((string?)metadata.Attribute("endParagraph"), out var last) || offset < 0) return anchor;
                end = new(last, offset);
            }
            if (anchor.CanLocate && state is TextCommentAnchorState.Attached or TextCommentAnchorState.Edited &&
                anchor.ParagraphId == paragraph && anchor.Start == start && anchor.Length == length && anchor.End == end)
                return anchor with { OriginalQuote = quote.Value, State = state };
            if (!anchor.CanLocate && length == 0 && end is null && state is not (TextCommentAnchorState.Attached or TextCommentAnchorState.Edited))
                return new(paragraph, start, 0, quote.Value, state);
            return anchor;
        }

        private static ImmutableArray<TextCommentStatus> History(XElement metadata, bool resolved)
        {
            var result = ImmutableArray.CreateBuilder<TextCommentStatus>();
            var ids = new HashSet<Guid>();
            foreach (var node in metadata.Elements(Id + "status").Take(TextComments.MaximumHistory))
            {
                if (!Guid.TryParse((string?)node.Attribute("id"), out var id) || id == Guid.Empty || !ids.Add(id) ||
                    (string?)node.Attribute("author") is not { Length: > 0 and <= TextComments.MaximumAuthorLength } author ||
                    string.IsNullOrWhiteSpace(author) || author.Any(char.IsControl) || Date((string?)node.Attribute("at")) is not { } at)
                    return [];
                result.Add(new(id, author, at, (string?)node.Attribute("resolved") == "1"));
            }
            return result.Count > 0 && result[^1].Resolved == resolved ? result.ToImmutable() : [];
        }

        private void Report()
        {
            if (_reported) return;
            _reported = true;
            notices.Add(Loss("DOC-COMMENTS", part, "部分批注使用扩展内容、表格列范围或无法确定的位置，原文件保留完整信息。"));
        }

        private sealed class Markers
        {
            internal TextRangePoint? Start, End, Reference;
            internal bool Ambiguous;
        }

        private sealed record NativeComment(string NumericId, int OriginalOrder, string? Parent, bool Resolved, TextCommentMessage Message);
    }

    private sealed class WordCommentWriter
    {
        private readonly ILookup<Guid, CommentMark> _locations;

        internal WordCommentWriter(PackageWriter package, TextDocument document,
            List<(string Id, string Type, string Target)> relationships)
        {
            if (document.CommentThreads.IsEmpty)
            {
                _locations = Array.Empty<CommentMark>().ToLookup(item => item.Point.ParagraphId);
                return;
            }
            var locations = new List<CommentMark>();
            var comments = new XElement(W + "comments", new XAttribute(XNamespace.Xmlns + "w14", W14),
                new XAttribute(XNamespace.Xmlns + "mc", WordCompatibility), new XAttribute(WordCompatibility + "Ignorable", "w14"));
            var extensions = new XElement(W15 + "commentsEx", new XAttribute(XNamespace.Xmlns + "w15", W15));
            var metadata = new XElement(Id + "commentAnchors");
            int next = 0;
            foreach (var thread in document.CommentThreads)
            {
                package.CheckCancellation();
                var paraIds = new Dictionary<Guid, string>();
                string rootId = next.ToString(CultureInfo.InvariantCulture);
                package.Identity(CommentKey("thread", rootId), thread.Id);
                var anchor = thread.Anchor;
                if (anchor.CanLocate)
                {
                    if (!anchor.IsPoint)
                    {
                        locations.Add(new(anchor.StartPoint, rootId, "commentRangeStart"));
                        locations.Add(new(anchor.EndPoint, rootId, "commentRangeEnd"));
                    }
                    locations.Add(new(anchor.EndPoint, rootId, "commentReference"));
                }
                metadata.Add(new XElement(Id + "thread", new XAttribute("id", rootId), new XAttribute("signature", Signature(thread.Messages[0])),
                    new XAttribute("paragraph", anchor.ParagraphId), new XAttribute("start", anchor.Start), new XAttribute("length", anchor.Length),
                    anchor.End is { } end ? new XAttribute("endParagraph", end.ParagraphId) : null,
                    anchor.End is { } at ? new XAttribute("endOffset", at.Offset) : null,
                    new XAttribute("state", anchor.State), new XElement(Id + "quote", anchor.OriginalQuote),
                    thread.History.Select(status => new XElement(Id + "status", new XAttribute("id", status.Id), new XAttribute("author", status.Author),
                        new XAttribute("at", status.At.ToString("O", CultureInfo.InvariantCulture)), new XAttribute("resolved", status.Resolved ? "1" : "0")))));
                foreach (var message in thread.Messages)
                {
                    string numeric = next++.ToString(CultureInfo.InvariantCulture);
                    string paraId = next.ToString("X8", CultureInfo.InvariantCulture);
                    paraIds.Add(message.Id, paraId);
                    package.Identity(CommentKey("message", numeric), message.Id);
                    comments.Add(new XElement(W + "comment", new XAttribute(W + "id", numeric), new XAttribute(W + "author", message.Author),
                        message.Initials is null ? null : new XAttribute(W + "initials", message.Initials),
                        message.CreatedAt is { } date ? new XAttribute(W + "date", date.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)) : null,
                        new XElement(W + "p", new XAttribute(W14 + "paraId", paraId), MessageRuns(message))));
                    extensions.Add(new XElement(W15 + "commentEx", new XAttribute(W15 + "paraId", paraId),
                        message.ReplyTo is { } parent ? new XAttribute(W15 + "paraIdParent", paraIds[parent]) : new XAttribute(W15 + "done", thread.Resolved ? "1" : "0")));
                }
            }
            _locations = locations.ToLookup(item => item.Point.ParagraphId);
            relationships.Add(("rIdComments", "comments", "comments.xml"));
            relationships.Add(("rIdCommentsExtended", CommentsExRelationship, "commentsExtended.xml"));
            relationships.Add(("rIdWorksCommentAnchors", CommentAnchorsRelationship, "jaliumCommentAnchors.xml"));
            package.Add("word/comments.xml", comments, WordMime + "comments+xml");
            package.Add("word/commentsExtended.xml", extensions, WordMime + "commentsExtended+xml");
            package.Add("word/jaliumCommentAnchors.xml", metadata);
        }

        internal bool HasAnchors(Guid paragraph) => _locations.Contains(paragraph);

        internal IEnumerable<int> Cuts(Guid paragraph) => _locations[paragraph].Select(item => item.Point.Offset);

        internal void Append(XElement owner, Guid paragraph, int at)
        {
            var marks = _locations[paragraph].Where(item => item.Point.Offset == at);
            foreach (var mark in marks.Where(item => item.Kind == "commentRangeEnd")) owner.Add(Element(mark));
            foreach (var mark in marks.Where(item => item.Kind == "commentRangeStart")) owner.Add(Element(mark));
            foreach (var mark in marks.Where(item => item.Kind == "commentReference"))
                owner.Add(new XElement(W + "r", Element(mark)));

            static XElement Element(CommentMark mark) => new(W + mark.Kind, new XAttribute(W + "id", mark.NumericId));
        }

        private sealed record CommentMark(TextRangePoint Point, string NumericId, string Kind);

        private static IEnumerable<XElement> MessageRuns(TextCommentMessage message)
        {
            int offset = 0;
            yield return new XElement(W + "r", new XElement(W + "annotationRef"));
            foreach (var mention in message.Mentions)
            {
                if (mention.Address is not { } address) continue;
                if (offset < mention.Start) yield return WriteRun(new TextRun(message.Body[offset..mention.Start]));
                string caption = message.Body.Substring(mention.Start, mention.Length);
                yield return new XElement(W + "fldSimple", new XAttribute(W + "instr", $" HYPERLINK \"mailto:{address}\" "),
                    new XElement(W + "r", new XElement(W + "rPr", new XElement(W + "color", new XAttribute(W + "val", "2B579A"))),
                        Literal(W + "t", caption)));
                offset = mention.Start + mention.Length;
            }
            if (offset < message.Body.Length) yield return WriteRun(new TextRun(message.Body[offset..]));
        }
    }

    private static DateTimeOffset? Date(string? date) => DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var value) ? value : null;

    private static string Signature(TextCommentMessage message) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        message.Author + "\n" + message.Body.ReplaceLineEndings("\n") + "\n" + message.CreatedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))));
}
