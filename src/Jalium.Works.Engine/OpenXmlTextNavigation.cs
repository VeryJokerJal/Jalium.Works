using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class TextNavigationReader(PackageReader package, string part, XElement body, ImmutableArray<CompatibilityNotice>.Builder notices,
        WordCommentReader comments, WordPermissionReader permissions)
    {
        private readonly HashSet<string> _bookmarks = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Name, TextRangePoint Point)> _starts = new(StringComparer.Ordinal);
        private readonly List<TextBookmarkRange> _ranges = [];
        private readonly List<XElement> _bodyMarkers = [];
        private readonly WordColumnBookmarkReader _columns = new(body, package.Cancellation);
        private bool _reported;

        internal ParagraphReader StartParagraph(Guid id)
        {
            ApplyBodyMarks(new(id, 0));
            comments.ParagraphStart(id);
            return new(this, id);
        }

        internal void CommentBoundary(XElement marker) => comments.Boundary(marker);
        internal bool IsColumnBookmarkMarker(XElement marker) => _columns.Contains(marker);
        internal void TableRow(XElement row, Guid table, Guid id) => _columns.RegisterRow(row, table, id);

        internal void BodyMark(XElement marker)
        {
            if (IsColumnBookmarkMarker(marker)) return;
            if (_bodyMarkers.Count < TextNavigation.MaximumBookmarkCount) _bodyMarkers.Add(marker);
            else Loss();
        }

        private void ApplyBodyMarks(TextRangePoint point)
        {
            foreach (var marker in _bodyMarkers) Mark(marker, point);
            _bodyMarkers.Clear();
        }
        internal Guid FieldIdentity(Guid paragraph, int index) => package.Identity(FieldKey(paragraph, index));
        internal Guid EquationIdentity(Guid paragraph, int index) => package.Identity(EquationKey(paragraph, index));
        private void Comment(XElement marker, Guid paragraph, int offset) => comments.Mark(marker, paragraph, offset);
        private void CommentParagraphEnd(Guid paragraph, int offset) => comments.ParagraphEnd(paragraph, offset);
        private void Permission(XElement marker, Guid paragraph, int offset) => permissions.Mark(marker, paragraph, offset);

        private void Loss()
        {
            if (_reported) return;
            _reported = true;
            notices.Add(OpenXmlFormat.Loss("DOC-NAVIGATION", part, "部分书签或扩展链接无法转换到可编辑正文。"));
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

        internal TextDocument Complete(TextDocument document)
        {
            if (_bodyMarkers.Count > 0)
            {
                var last = TextNavigation.Story(document).Last();
                ApplyBodyMarks(new(last.Id, last.Text.Length));
            }
            if (_starts.Count != 0) Loss();
            foreach (var (name, scope) in _columns.Ranges(Loss))
            {
                if (_ranges.Count == TextNavigation.MaximumBookmarkCount || !_bookmarks.Add(name))
                {
                    Loss();
                    continue;
                }
                var empty = new TextRangePoint(Guid.Empty, 0);
                _ranges.Add(new(package.Identity(ColumnBookmarkKey(scope.TableId, name)), name, empty, empty) { TableColumns = scope });
            }
            return _ranges.Count == 0 ? document : TextNavigation.AttachImportedBookmarks(document, _ranges, Loss);
        }

        private void Mark(XElement marker, TextRangePoint point)
        {
            if (IsColumnBookmarkMarker(marker)) return;
            string? id = Attr(marker, "id");
            if (id is not { Length: >= 1 and <= 24 } || marker.Attributes().Any(attribute =>
                !attribute.IsNamespaceDeclaration && attribute.Name.LocalName is not ("id" or "name")))
            {
                Loss();
                return;
            }
            if (marker.Name.LocalName == "bookmarkStart")
            {
                if (_starts.Count + _ranges.Count >= TextNavigation.MaximumBookmarkCount ||
                    Attr(marker, "name") is not { } name || !TextNavigation.IsBookmarkName(name) ||
                    !_starts.TryAdd(id, (name, point)))
                    Loss();
                return;
            }
            if (!_starts.Remove(id, out var from) || !_bookmarks.Add(from.Name))
            {
                Loss();
                return;
            }
            _ranges.Add(new(package.Identity(BookmarkKey(from.Point.ParagraphId, from.Name)), from.Name, from.Point, point));
        }

        internal sealed class ParagraphReader(TextNavigationReader owner, Guid paragraph)
        {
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

            internal void Mark(XElement marker) => owner.Mark(marker, new(paragraph, _offset));

            internal TextParagraph Apply(TextParagraph model)
            {
                var links = ImmutableArray.CreateBuilder<ParagraphLink>(_links.Count);
                foreach (var item in _links)
                    if (owner.Link(paragraph, links.Count, item.Element, item.Start, item.Length) is { } link)
                        links.Add(link);
                owner.CommentParagraphEnd(paragraph, _offset);
                return model with { Links = links.ToImmutable() };
            }
        }
    }

    private sealed class TextNavigationWriter(PackageWriter package, TextDocument document, WordCommentWriter comments,
        WordRevisionWriter revisions, WordNoteWriter notes, WordPermissionWriter permissions, string hyperlinkStyleId)
    {
        private readonly Dictionary<string, string> _external = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, (TextBookmarkRange Range, int Number)> _numbered = TextNavigation.Bookmarks(document)
            .Where(mark => mark.TableColumns is not null || mark.Start.ParagraphId != mark.End.ParagraphId)
            .Select((mark, index) => (Range: mark, Number: index)).ToDictionary(item => item.Range.Id);
        private ILookup<Guid, (TextBookmarkRange Range, int Number)>? _ending;
        private ILookup<Guid, (TextBookmarkRange Range, int Number)>? _tableStarts, _tableEnds;
        private readonly ILookup<Guid, TextFieldSpan> _openingFields = document.FieldSpans.Select((span, ordinal) =>
        {
            package.Identity(WordFieldSpanKey(ordinal), span.Id);
            return span;
        }).ToLookup(span => span.Start.ParagraphId);
        private readonly ILookup<Guid, TextFieldSpan> _closingFields = document.FieldSpans.ToLookup(span => span.End.ParagraphId);
        private int _nextBookmark;
        private ILookup<Guid, (TextBookmarkRange Range, int Number)> Ending =>
            _ending ??= _numbered.Values.Where(item => item.Range.TableColumns is null).ToLookup(item => item.Range.End.ParagraphId);
        private IEnumerable<(TextBookmarkRange Range, int Number)> TableBookmarks =>
            _numbered.Values.Where(item => item.Range.TableColumns is not null);
        private readonly HashSet<uint> _paragraphIds = [];
        internal bool HasLinks { get; private set; }
        internal XAttribute? NativeParagraphIdentity(TextParagraph paragraph) => paragraph.NativeParagraphId is > 0 and <= int.MaxValue &&
            _paragraphIds.Add(paragraph.NativeParagraphId.Value)
            ? new XAttribute(Word14 + "paraId", paragraph.NativeParagraphId.Value.ToString("X8", CultureInfo.InvariantCulture)) : null;
        internal WordRevisionWriter Revisions => revisions;

        internal bool HasAnnotations(Guid paragraph) => comments.HasAnchors(paragraph) || revisions.HasRevisions(paragraph) ||
            revisions.HasParagraphFormat(paragraph) || revisions.HasParagraphMark(paragraph) ||
            notes.HasNotes(paragraph) || permissions.Cuts(paragraph).Any() || Ending.Contains(paragraph) ||
            _openingFields.Contains(paragraph) || _closingFields.Contains(paragraph);
        internal void EquationIdentity(Guid paragraph, int index, Guid equation) => package.Identity(EquationKey(paragraph, index), equation);

        internal (string Id, string Type, string Target)[] Relationships
            => _external.Select(relation => (relation.Value, "hyperlink", relation.Key)).ToArray();

        internal IEnumerable<XElement> OpenTableBookmarks(Guid row)
        {
            _tableStarts ??= TableBookmarks.ToLookup(item => item.Range.TableColumns!.FirstRowId);
            foreach (var (bookmark, number) in _tableStarts[row])
            {
                var scope = bookmark.TableColumns!;
                package.Identity(ColumnBookmarkKey(scope.TableId, bookmark.Name), bookmark.Id);
                yield return new XElement(W + "bookmarkStart", BookmarkId(number), new XAttribute(W + "name", bookmark.Name),
                    new XAttribute(W + "colFirst", scope.FirstColumn), new XAttribute(W + "colLast", scope.LastColumn));
            }
        }

        internal IEnumerable<XElement> CloseTableBookmarks(Guid row)
        {
            _tableEnds ??= TableBookmarks.ToLookup(item => item.Range.TableColumns!.LastRowId);
            foreach (var (_, number) in _tableEnds[row])
                yield return new XElement(W + "bookmarkEnd", BookmarkId(number));
        }

        internal void Append(XElement element, TextParagraph paragraph, Func<TextRun, XElement> writeContent)
        {
            package.CheckCancellation();
            paragraph = TextReferenceFields.WithoutExportedLinks(paragraph);
            var bookmarks = paragraph.Bookmarks.Where(bookmark => bookmark.TableColumns is null).Select(bookmark =>
            {
                package.Identity(BookmarkKey(paragraph.Id, bookmark.Name), bookmark.Id);
                return (Bookmark: bookmark, Number: _numbered.TryGetValue(bookmark.Id, out var cross) ? cross.Number : _numbered.Count + _nextBookmark++);
            }).ToArray();
            var starts = bookmarks.ToLookup(item => item.Bookmark.Start);
            var ends = bookmarks.Where(item => item.Bookmark.Length > 0)
                .Select(item => (Offset: item.Bookmark.Start + item.Bookmark.Length, item.Number, item.Bookmark.Start))
                .Concat(Ending[paragraph.Id].Select(item => (item.Range.End.Offset, item.Number, Start: -1)))
                .ToLookup(item => item.Offset);
            var fields = paragraph.Fields.IsEmpty ? null : new WordFieldWriter(package.Identity, paragraph.Id, paragraph.Fields);
            var review = revisions.HasRevisions(paragraph.Id) ? revisions.At(paragraph.Id) : null;
            fields?.Prepare();
            ParagraphLink? current = null;
            XElement parent = element;
            int offset = 0, lastMark = -1, linkIndex = 0;
            var noteCuts = notes.Cuts(paragraph.Id).ToHashSet();
            var fieldStarts = _openingFields[paragraph.Id].ToLookup(span => span.Start.Offset);
            var fieldEnds = _closingFields[paragraph.Id].ToLookup(span => span.End.Offset);
            if (paragraph.Fields is [var directory] && directory.Start == 0 && directory.Length == paragraph.Text.Length &&
                directory.Definition.HasResult && TextFieldSpans.IsDirectoryInstruction(directory.Definition.Code))
                AddMarks(element, 0);
            var guides = paragraph.PhoneticGuides.IsEmpty ? null : new WordGuideWriter(paragraph.PhoneticGuides);
            foreach (var segment in TextNavigation.Segments(paragraph,
                comments.Cuts(paragraph.Id).Concat(review?.Cuts ?? []).Concat(noteCuts).Concat(permissions.Cuts(paragraph.Id))
                    .Concat(ends.Select(group => group.Key)).Concat(fieldStarts.Select(group => group.Key)).Concat(fieldEnds.Select(group => group.Key))))
            {
                if (fieldStarts.Contains(segment.Offset) || fieldEnds.Contains(segment.Offset))
                {
                    AddMarks(element, segment.Offset);
                    current = null;
                    parent = element;
                }
                if (segment.Link != current)
                {
                    current = segment.Link;
                    parent = current is null ? element : WriteLink(paragraph.Id, current, linkIndex++);
                    if (current is not null) element.Add(parent);
                }
                AddMarks(guides?.Inside(segment.Offset) ?? parent, segment.Offset);
                var destination = guides?.Destination(parent, segment.Offset, segment.Run) ?? parent;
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
                if (review is null) destination.Add(run);
                else review.Visible(destination, segment.Offset, segment.Run, run);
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
                    foreach (var _ in fieldEnds[at]) owner.Add(WordFieldWriter.NativeMarker("end"));
                    foreach (var close in ends[at].OrderByDescending(item => item.Start).ThenByDescending(item => item.Number))
                        owner.Add(new XElement(W + "bookmarkEnd", BookmarkId(close.Number)));
                    foreach (var open in starts[at].OrderByDescending(item => item.Bookmark.End is null ? item.Bookmark.Length : int.MaxValue))
                    {
                        owner.Add(new XElement(W + "bookmarkStart", BookmarkId(open.Number), new XAttribute(W + "name", open.Bookmark.Name)));
                        if (open.Bookmark.Length == 0 && open.Bookmark.End is null)
                            owner.Add(new XElement(W + "bookmarkEnd", BookmarkId(open.Number)));
                    }
                    comments.Append(owner, paragraph.Id, at);
                    permissions.Append(owner, paragraph.Id, at);
                    if (noteCuts.Contains(at)) notes.Append(owner, paragraph.Id, at);
                    foreach (var field in fieldStarts[at]) OpenWordFieldSpan(owner, field);
                }
            }
        }

        private static XAttribute BookmarkId(int number) => new(W + "id", number.ToString(CultureInfo.InvariantCulture));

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
    private static string ColumnBookmarkKey(Guid table, string name) => $"table:{table:N}:bookmark:{name}";
}
