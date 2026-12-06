using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct WordPdfLinkTarget(string? Destination, Uri? Address, string? Description)
{
    internal static WordPdfLinkTarget? Resolve(ParagraphLink link, IReadOnlyDictionary<string, string> bookmarks)
    {
        if (link.Kind == TextLinkKind.Bookmark && bookmarks.TryGetValue(link.Target, out var name))
            return new(name, null, link.ScreenTip);
        return TextNavigation.TryBrowserTarget(link, out var address) && address is not null
            ? new(null, address, link.ScreenTip) : null;
    }
}

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        // Work from the final positioned lines shared by the PDF backends. Bookmark ends are
        // editable range boundaries; a PDF destination itself points to the range's start.
        private sealed class WordPdfNavigation
        {
            private readonly Dictionary<Guid, ParagraphBookmarks> _paragraphs = [];
            private readonly Dictionary<Guid, WordPdfLinkTarget> _targets = [];
            private readonly Dictionary<string, Location> _locations = new(StringComparer.Ordinal);
            private readonly List<string> _bookmarkOrder = [];
            private readonly List<LinkRegion> _regions = [];

            private WordPdfNavigation(TextParagraph[] annotated)
            {
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var paragraph in annotated)
                {
                    if (paragraph.Bookmarks.IsEmpty) continue;
                    var starts = paragraph.Bookmarks.OrderBy(mark => mark.Start).ToArray();
                    _paragraphs.Add(paragraph.Id, new(starts, paragraph.Text.Length));
                    foreach (var mark in starts)
                    {
                        names.Add(mark.Name, mark.Name);
                        _bookmarkOrder.Add(mark.Name);
                    }
                }
                foreach (var link in annotated.SelectMany(paragraph => paragraph.Links))
                    if (WordPdfLinkTarget.Resolve(link, names) is { } target)
                        _targets.Add(link.Id, target);
            }

            internal static WordPdfNavigation? Create(TextDocument document)
            {
                var paragraphs = TextNavigation.Story(document)
                    .Where(paragraph => !paragraph.Bookmarks.IsEmpty || !paragraph.Links.IsEmpty).ToArray();
                return paragraphs.Length == 0 ? null : new(paragraphs);
            }

            internal bool NeedsOffsets(Guid paragraph) => _paragraphs.ContainsKey(paragraph);

            internal void AddLine(int page, ParagraphLine line, float x, float y, float width, float ascent, FixedPageRect clip,
                bool repeated = false, Func<int, bool, int>? sourceOffset = null)
            {
                var book = repeated ? null : _paragraphs.GetValueOrDefault(line.ParagraphId);
                var text = line.Body;
                bool hasLinks = _targets.Count != 0 && text.Spans.Any(span => span.Link is not null);
                if (book is null && !hasLinks) return;
                if (line.ClipLineBox)
                    clip = Intersect(clip, new(x + Math.Min(0, line.Indent), y + line.Before,
                        x + width - Math.Min(0, line.RightIndent), y + line.Before + line.LineHeight));
                if (clip.Width <= 0 || clip.Height <= 0) return;

                var body = line.PlaceBody(x, y, width, ascent);
                var (left, baseline, expansion) = LineOrigin(text, body.Left, body.Top, body.Width, line.Alignment);
                if (book is not null) LocateBookmarks(book, text, page, left, body.Top, expansion, clip, sourceOffset);
                if (hasLinks) AddLinkRegions(text, page, left, baseline, expansion, clip, repeated);
            }

            private void LocateBookmarks(ParagraphBookmarks book, TextLine text, int page, float left, float top,
                float expansion, FixedPageRect clip, Func<int, bool, int>? sourceOffset)
            {
                if (book.Next == book.Starts.Length) return;
                top = Math.Clamp(top, clip.Top, clip.Bottom);
                var trailing = new Location(page, Math.Clamp(left + text.Width + text.JustificationSlots * expansion, clip.Left, clip.Right), top);
                bool firstLine = book.Last is null;
                book.Last = trailing;
                int end = sourceOffset?.Invoke(text.SourceEnd, false) ?? text.SourceEnd;
                bool lastText = book.Length == 0 || end >= book.Length;
                if (!Due(book.Starts[book.Next])) return;
                var offsets = text.Complex?.Offsets(expansion);
                while (book.Next < book.Starts.Length && Due(book.Starts[book.Next]))
                {
                    var mark = book.Starts[book.Next++];
                    float caret = FindCaret(mark.Start);
                    _locations.Add(mark.Name, new(page, Math.Clamp(caret, clip.Left, clip.Right), top));
                }

                bool Due(ParagraphBookmark mark) => lastText || mark.Start < end || firstLine && mark.Start == 0;

                float FindCaret(int offset)
                {
                    float next = left;
                    for (int index = 0; index < text.Spans.Count; index++)
                    {
                        var span = text.Spans[index];
                        float at = offsets is null ? next : left + offsets[index];
                        next += span.Advance(expansion);
                        if (span.SourceStart < 0 || span.NoteId.HasValue || span.PrintAnnotation) continue;
                        int startAt = sourceOffset?.Invoke(span.SourceStart, true) ?? span.SourceStart;
                        int endAt = sourceOffset?.Invoke(span.SourceEnd, false) ?? span.SourceEnd;
                        if (offset <= startAt) return at;
                        if (offset >= endAt) continue;
                        if (offsets is null && span.Font is { } font && span.Text.Length == endAt - startAt)
                            return at + font.MeasureText(span.Text[..(offset - startAt)]);
                        // A shaped cluster is atomic even if several UTF-16 positions address it.
                        return at;
                    }
                    return text.Spans.Count == 0 ? left : trailing.Left;
                }
            }

            private void AddLinkRegions(TextLine text, int page, float left, float baseline, float expansion, FixedPageRect clip,
                bool repeated)
            {
                ParagraphLink? open = null;
                FixedPageRect previous = default;
                int[]? visual = text.Complex?.VisualOrder;
                for (int index = 0; index < text.Spans.Count; index++)
                {
                    var span = text.Spans[visual?[index] ?? index];
                    float x = left;
                    left += span.Advance(expansion);
                    if (span.Link is not { } link || !_targets.ContainsKey(link.Id))
                    {
                        Close();
                        continue;
                    }
                    var (above, below) = span.Picture is { } picture ? ((float)picture.Frame.Height, 0f) :
                        span.Equation is { } equation ? (equation.Above, equation.Below) :
                        span.Font is { } font ? (-font.Metrics.Ascent, font.Metrics.Descent) : (text.Ascent, text.Height - text.Ascent);
                    var rect = Intersect(new(x, baseline - above, x + span.Width, baseline + below), clip);
                    if (rect.Width <= 0 || rect.Height <= 0) continue;
                    if (!ReferenceEquals(open, link))
                    {
                        Close();
                        open = link;
                        previous = rect;
                    }
                    else previous = new(Math.Min(previous.Left, rect.Left), Math.Min(previous.Top, rect.Top),
                        Math.Max(previous.Right, rect.Right), Math.Max(previous.Bottom, rect.Bottom));
                }
                Close();

                void Close()
                {
                    if (open is null) return;
                    _regions.Add(new(page, open.Id, previous, repeated));
                    open = null;
                }
            }

            internal void WriteTo(NativePdfWriter writer, PdfWordTagPlan? tags = null,
                Func<int, WordPrintProjection?>? printProjection = null)
            {
                foreach (var book in _paragraphs.Values)
                    if (book.Last is { } last)
                        for (; book.Next < book.Starts.Length; book.Next++) _locations.Add(book.Starts[book.Next].Name, last);
                var destinations = new HashSet<string>(StringComparer.Ordinal);
                foreach (string name in _bookmarkOrder)
                {
                    if (!_locations.TryGetValue(name, out var at)) continue;
                    if (printProjection is not null)
                    {
                        if (printProjection(at.Page) is not { } placement) continue;
                        at = new(placement.Side, placement.Left + at.Left * placement.Scale, placement.Top + at.Top * placement.Scale);
                    }
                    var page = writer.PageAt(at.Page);
                    writer.AddDestination(name, at.Page, Math.Clamp(at.Left, 0, page.Width), Math.Clamp(at.Top, 0, page.Height));
                    destinations.Add(name);
                    if (name[0] != '_') writer.AddOutlineItem(name, name);
                }
                var regions = VisibleRegions();
                if (tags is null)
                {
                    foreach (var region in regions)
                        WriteLink(region.Page, _targets[region.Link], region.Bounds);
                    return;
                }

                // A logical link has one focus stop per page, with a separate hit region for each
                // wrapped or bidirectional fragment. Repeated table headers are page artifacts.
                foreach (var group in regions.GroupBy(region => (region.Page, region.Link)))
                {
                    var (page, link) = group.Key;
                    if (tags.InteractiveLink(link) is not { } tag) continue;
                    var quads = group.Select(region => region.Bounds).ToImmutableArray();
                    double left = quads.Min(rect => rect.Left), top = quads.Min(rect => rect.Top);
                    double right = quads.Max(rect => rect.Left + rect.Width), bottom = quads.Max(rect => rect.Top + rect.Height);
                    WriteLink(page, _targets[link], new(left, top, right - left, bottom - top),
                        quads.Length > 1 ? quads : default);
                    tags.RecordLink(page, tag);
                }

                IEnumerable<(int Page, Guid Link, NativePdfRect Bounds)> VisibleRegions()
                {
                    foreach (var region in _regions)
                    {
                        if (tags is not null && region.Repeated) continue;
                        var target = _targets[region.Link];
                        if (target.Destination is { } name && !destinations.Contains(name)) continue;
                        int number = region.Page;
                        var bounds = region.Bounds;
                        if (printProjection is not null)
                        {
                            if (printProjection(number) is not { } placement) continue;
                            number = placement.Side;
                            bounds = Intersect(placement.Place(bounds), placement.Cell);
                        }
                        var page = writer.PageAt(number);
                        bounds = Intersect(bounds, FixedPageRect.Create((float)page.Width, (float)page.Height));
                        if (bounds.Width > 0 && bounds.Height > 0)
                            yield return (number, region.Link, new(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
                    }
                }

                void WriteLink(int page, WordPdfLinkTarget target, NativePdfRect bounds, ImmutableArray<NativePdfRect> quads = default)
                {
                    var native = writer.PageAt(page);
                    if (target.Destination is { } name) native.AddNamedLink(bounds, name, target.Description, quads);
                    else native.AddWebLink(bounds, target.Address!, target.Description, quads);
                }
            }

            private sealed class ParagraphBookmarks(ParagraphBookmark[] starts, int length)
            {
                internal ParagraphBookmark[] Starts { get; } = starts;
                internal int Length { get; } = length;
                internal int Next;
                internal Location? Last;
            }

            private readonly record struct Location(int Page, float Left, float Top);
            private readonly record struct LinkRegion(int Page, Guid Link, FixedPageRect Bounds, bool Repeated);
        }

        private static FixedPageRect Intersect(FixedPageRect first, FixedPageRect second) =>
            new(Math.Max(first.Left, second.Left), Math.Max(first.Top, second.Top),
                Math.Min(first.Right, second.Right), Math.Min(first.Bottom, second.Bottom));
    }
}
