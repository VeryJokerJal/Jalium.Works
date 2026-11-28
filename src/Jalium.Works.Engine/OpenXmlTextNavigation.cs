using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class TextNavigationReader(PackageReader package, string part, ImmutableArray<CompatibilityNotice>.Builder notices,
        WordCommentReader comments, WordPermissionReader permissions)
    {
        private readonly HashSet<string> _bookmarks = new(StringComparer.OrdinalIgnoreCase);
        private bool _reported;

        internal ParagraphReader StartParagraph(Guid id) => new(this, id);
        internal Guid FieldIdentity(Guid paragraph, int index) => package.Identity(FieldKey(paragraph, index));
        internal Guid EquationIdentity(Guid paragraph, int index) => package.Identity(EquationKey(paragraph, index));
        private void Comment(XElement marker, Guid paragraph, int offset) => comments.Mark(marker, paragraph, offset);
        private void Permission(XElement marker, Guid paragraph, int offset) => permissions.Mark(marker, paragraph, offset);

        private void Loss()
        {
            if (_reported) return;
            _reported = true;
            notices.Add(OpenXmlFormat.Loss("DOC-NAVIGATION", part, "部分跨段书签或扩展链接只随原文件保留。"));
        }

        private ParagraphLink? Link(Guid paragraph, int index, XElement element, int start, int length)
        {
            var id = RelationshipId(element);
            var anchor = Attr(element, "anchor");
            var tooltip = Attr(element, "tooltip");
            var kind = id is null ? TextLinkKind.Bookmark : TextLinkKind.External;
            var target = id is null ? anchor : package.ExternalHyperlink(part, id);
            var subAddress = id is null ? null : anchor;
            if (target is null || !TextNavigation.ValidTarget(kind, target, subAddress, tooltip) ||
                element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                    attribute.Name.LocalName is not ("id" or "anchor" or "tooltip" or "history")) ||
                element.Ancestors(element.Name).Any() || element.Elements(element.Name).Any())
            {
                Loss();
                return null;
            }
            if (id is not null) package.PreserveExternal(part, id);
            return new ParagraphLink(package.Identity(LinkKey(paragraph, index)), start, length, kind, target, tooltip, subAddress);
        }

        private ParagraphBookmark? Bookmark(Guid paragraph, string name, int start, int length)
        {
            if (_bookmarks.Count >= TextNavigation.MaximumBookmarkCount || !TextNavigation.IsBookmarkName(name) || !_bookmarks.Add(name))
            {
                Loss();
                return null;
            }
            return new ParagraphBookmark(package.Identity(BookmarkKey(paragraph, name)), name, start, length);
        }

        internal sealed class ParagraphReader(TextNavigationReader owner, Guid paragraph)
        {
            private readonly Dictionary<string, (string Name, int Offset)> _starts = new(StringComparer.Ordinal);
            private readonly List<ParagraphBookmark> _bookmarks = [];
            private readonly List<(XElement Element, int Start, int Length)> _links = [];
            private int _offset;
            internal int Offset => _offset;
            internal void Comment(XElement marker) => owner.Comment(marker, paragraph, _offset);
            internal void Permission(XElement marker) => owner.Permission(marker, paragraph, _offset);

            internal void AddText(int length, XElement? link)
            {
                if (link is not null)
                {
                    if (_links.Count > 0 && _links[^1] is var last && ReferenceEquals(last.Element, link) && last.Start + last.Length == _offset)
                        _links[^1] = (link, last.Start, last.Length + length);
                    else if (_links.Count < TextNavigation.MaximumPerParagraph)
                        _links.Add((link, _offset, length));
                    else owner.Loss();
                }
                _offset += length;
            }

            internal void Mark(XElement marker)
            {
                string? id = Attr(marker, "id");
                if (id is not { Length: >= 1 and <= 24 } || marker.Attributes().Any(attribute =>
                    !attribute.IsNamespaceDeclaration && attribute.Name.LocalName is not ("id" or "name")))
                {
                    owner.Loss();
                    return;
                }
                if (marker.Name.LocalName == "bookmarkStart")
                {
                    if (_starts.Count >= TextNavigation.MaximumPerParagraph || Attr(marker, "name") is not { } name ||
                        !_starts.TryAdd(id, (name, _offset)))
                        owner.Loss();
                    return;
                }
                if (!_starts.Remove(id, out var from) || _bookmarks.Count >= TextNavigation.MaximumPerParagraph)
                {
                    owner.Loss();
                    return;
                }
                if (owner.Bookmark(paragraph, from.Name, from.Offset, _offset - from.Offset) is { } bookmark)
                    _bookmarks.Add(bookmark);
            }

            internal TextParagraph Apply(TextParagraph model)
            {
                if (_starts.Count != 0) owner.Loss();
                var links = ImmutableArray.CreateBuilder<ParagraphLink>(_links.Count);
                foreach (var item in _links)
                    if (owner.Link(paragraph, links.Count, item.Element, item.Start, item.Length) is { } link)
                        links.Add(link);
                return model with { Links = links.ToImmutable(), Bookmarks = [.. _bookmarks.OrderBy(mark => mark.Start)] };
            }
        }
    }

    private sealed class TextNavigationWriter(PackageWriter package, WordCommentWriter comments, WordRevisionWriter revisions,
        WordNoteWriter notes, WordPermissionWriter permissions, string hyperlinkStyleId)
    {
        private readonly Dictionary<string, string> _external = new(StringComparer.Ordinal);
        private int _nextBookmark;
        internal bool HasLinks { get; private set; }
        internal bool HasAnnotations(Guid paragraph) => comments.HasAnchors(paragraph) || revisions.HasRevisions(paragraph) ||
            notes.HasNotes(paragraph) || permissions.Cuts(paragraph).Any();
        internal void EquationIdentity(Guid paragraph, int index, Guid equation) => package.Identity(EquationKey(paragraph, index), equation);

        internal (string Id, string Type, string Target)[] Relationships
            => _external.Select(relation => (relation.Value, "hyperlink", relation.Key)).ToArray();

        internal void Append(XElement element, TextParagraph paragraph, Func<TextRun, XElement> writeContent)
        {
            package.CheckCancellation();
            paragraph = TextReferenceFields.WithoutExportedLinks(paragraph);
            var bookmarks = paragraph.Bookmarks.Select(bookmark =>
            {
                package.Identity(BookmarkKey(paragraph.Id, bookmark.Name), bookmark.Id);
                return (Bookmark: bookmark, Id: (_nextBookmark++).ToString(CultureInfo.InvariantCulture));
            }).ToArray();
            var starts = bookmarks.ToLookup(item => item.Bookmark.Start);
            var ends = bookmarks.Where(item => item.Bookmark.Length > 0).ToLookup(item => item.Bookmark.Start + item.Bookmark.Length);
            var fields = paragraph.Fields.IsEmpty ? null : new WordFieldWriter(package, paragraph.Id, paragraph.Fields);
            var review = revisions.HasRevisions(paragraph.Id) ? revisions.At(paragraph.Id) : null;
            fields?.Prepare();
            ParagraphLink? current = null;
            XElement parent = element;
            int offset = 0, lastMark = -1, linkIndex = 0;
            var noteCuts = notes.Cuts(paragraph.Id).ToHashSet();
            foreach (var segment in TextNavigation.Segments(paragraph,
                comments.Cuts(paragraph.Id).Concat(review?.Cuts ?? []).Concat(noteCuts).Concat(permissions.Cuts(paragraph.Id))))
            {
                if (segment.Link != current)
                {
                    current = segment.Link;
                    parent = current is null ? element : WriteLink(paragraph.Id, current, linkIndex++);
                    if (current is not null) element.Add(parent);
                }
                AddMarks(parent, segment.Offset);
                var run = writeContent(segment.Run);
                if (current is not null && segment.Run.Format.CharacterStyleId is null &&
                    segment.Run.Picture is null && segment.Run.Equation is null && segment.Run.ContentControl is null)
                {
                    var properties = Child(run, "rPr");
                    if (properties is null)
                    {
                        properties = new XElement(W + "rPr");
                        run.AddFirst(properties);
                    }
                    properties.AddFirst(StyleProperty("rStyle", hyperlinkStyleId));
                }
                if (review is null) parent.Add(run);
                else review.Visible(parent, segment.Offset, segment.Run, run);
                offset = segment.Offset + segment.Run.Text.Length;
            }
            AddMarks(element, offset);

            void AddMarks(XElement owner, int at)
            {
                if (lastMark == at)
                    return;
                lastMark = at;
                review?.Removed(owner, at);
                if (fields is null) AddBoundaryMarks();
                else fields.Append(owner, at, AddBoundaryMarks);

                void AddBoundaryMarks()
                {
                    foreach (var close in ends[at].OrderByDescending(item => item.Bookmark.Start).ThenByDescending(item => int.Parse(item.Id, CultureInfo.InvariantCulture)))
                        owner.Add(new XElement(W + "bookmarkEnd", new XAttribute(W + "id", close.Id)));
                    foreach (var open in starts[at].OrderByDescending(item => item.Bookmark.Length))
                    {
                        owner.Add(new XElement(W + "bookmarkStart", new XAttribute(W + "id", open.Id), new XAttribute(W + "name", open.Bookmark.Name)));
                        if (open.Bookmark.Length == 0)
                            owner.Add(new XElement(W + "bookmarkEnd", new XAttribute(W + "id", open.Id)));
                    }
                    comments.Append(owner, paragraph.Id, at);
                    permissions.Append(owner, paragraph.Id, at);
                    if (noteCuts.Contains(at)) notes.Append(owner, paragraph.Id, at);
                }
            }
        }

        private XElement WriteLink(Guid paragraph, ParagraphLink link, int index)
        {
            HasLinks = true;
            package.Identity(LinkKey(paragraph, index), link.Id);
            var element = new XElement(W + "hyperlink",
                link.ScreenTip is { } tooltip ? new XAttribute(W + "tooltip", tooltip) : null);
            if (link.Kind == TextLinkKind.Bookmark)
                element.SetAttributeValue(W + "anchor", link.Target);
            else
            {
                if (!_external.TryGetValue(link.Target, out var id))
                {
                    id = $"rIdLink{_external.Count + 1}";
                    _external.Add(link.Target, id);
                }
                element.SetAttributeValue(R + "id", id);
                if (link.TargetAnchor is not null)
                    element.SetAttributeValue(W + "anchor", link.TargetAnchor);
            }
            return element;
        }
    }

    private static string LinkKey(Guid paragraph, int index) => $"paragraph:{paragraph:N}:link:{index}";
    private static string BookmarkKey(Guid paragraph, string name) => $"paragraph:{paragraph:N}:bookmark:{name}";
}
