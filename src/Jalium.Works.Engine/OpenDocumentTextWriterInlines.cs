using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private sealed partial class Writer
    {
        private List<object> Inline(TextParagraph paragraph, TextStyleProperties inherited)
        {
            var sequence = new List<object>();
            var links = paragraph.Links.OrderBy(item => item.Start).ToArray();
            var markers = paragraph.Bookmarks.SelectMany(bookmark => bookmark.Length == 0 || bookmark.End is not null || bookmark.TableColumns is not null
                ? new[] { (At: bookmark.Start, Xml: Bookmark("bookmark", bookmark)) }
                : new[] { (At: bookmark.Start, Xml: Bookmark("bookmark-start", bookmark)),
                    (At: bookmark.Start + bookmark.Length, Xml: Bookmark("bookmark-end", bookmark)) })
                .OrderBy(item => item.At).ToArray();
            var notes = _noteAnchors[paragraph.Id].ToArray();
            var guides = paragraph.PhoneticGuides;
            int link = 0, mark = 0, note = 0, offset = 0, guide = 0;
            XElement? active = null, guideBase = null;
            foreach (var run in paragraph.Runs)
            {
                token.ThrowIfCancellationRequested();
                Boundary();
                if (run.Picture is { } photo)
                {
                    Add(Picture(photo));
                    continue;
                }
                int start = offset;
                int end = start + run.Text.Length;
                string? style = InlineStyle(run.Format, inherited);
                while (offset < end)
                {
                    Boundary();
                    int next = end;
                    if (guide < guides.Length)
                    {
                        var current = guides[guide];
                        if (offset == current.Start && guideBase is null)
                        {
                            var basis = new XElement(Text + "ruby-base");
                            Add(WriteGuide(current, basis));
                            guideBase = basis;
                        }
                        next = Math.Min(next, guideBase is null ? current.Start : current.Start + current.Length);
                    }
                    if (link < links.Length) next = Math.Min(next, active is null ? links[link].Start : links[link].Start + links[link].Length);
                    if (mark < markers.Length) next = Math.Min(next, markers[mark].At);
                    if (note < notes.Length) next = Math.Min(next, notes[note].Note.Offset);
                    string text = run.Text.Substring(offset - start, next - offset);
                    var content = WhiteText(text);
                    if (style is null)
                        foreach (var element in content) Add(element);
                    else Add(new XElement(Text + "span", Attribute(Text + "style-name", style), content));
                    offset = next;
                }
            }
            Boundary();
            return sequence;

            void Boundary()
            {
                if (guideBase is not null && offset >= guides[guide].Start + guides[guide].Length)
                {
                    guideBase = null;
                    guide++;
                }
                if (active is not null && offset >= links[link].Start + links[link].Length)
                {
                    active = null;
                    link++;
                }
                while (mark < markers.Length && markers[mark].At <= offset) Add(markers[mark++].Xml);
                while (note < notes.Length && notes[note].Note.Offset <= offset) Add(WriteNote(notes[note++]));
                if (active is null && link < links.Length && links[link].Start == offset)
                {
                    var range = links[link];
                    string address = range.Kind == TextLinkKind.Bookmark ? "#" + Uri.EscapeDataString(range.Target) :
                        range.Target + (range.TargetAnchor is null ? "" : "#" + Uri.EscapeDataString(range.TargetAnchor));
                    active = new XElement(Text + "a", Attribute(Link + "type", "simple"), Attribute(Link + "href", address),
                        Attribute(Link + "title", range.ScreenTip));
                    sequence.Add(active);
                }
            }

            void Add(object item)
            {
                if (guideBase is not null) guideBase.Add(item);
                else if (active is null) sequence.Add(item);
                else active.Add(item);
            }
            static XElement Bookmark(string element, ParagraphBookmark bookmark) =>
                new(Text + element, Attribute(Text + "name", bookmark.Name));
        }

        private string? InlineStyle(TextFormat format, TextStyleProperties inherited, AutomaticStyles? registry = null)
        {
            var effective = _resolver.EffectiveRun(format, inherited);
            var properties = new TextStyleProperties(format.Font ?? (format.Fonts is null ? null : effective.Font),
                format.PointSize, format.Color ?? (format.ThemeColor is null ? null : effective.Color),
                Flag(format.Bold, TextFormatOverride.Bold), Flag(format.Italic, TextFormatOverride.Italic),
                Flag(format.Underline, TextFormatOverride.Underline))
            {
                Emphasis = format.Emphasis,
                Fonts = format.Fonts is null ? null : effective.Fonts
            };
            return (registry ?? _bodyStyles).Register("text", format.CharacterStyleId, CharacterProperties(properties));

            bool? Flag(bool enabled, TextFormatOverride flag) => enabled ? true : format.ExplicitOverrides.HasFlag(flag) ? false : null;
        }

        private string RegisterPictureResource(RasterAsset asset)
        {
            bool png = asset.Format == RasterFormat.Png;
            var path = $"Pictures/{asset.Id:N}.{(png ? "png" : "jpg")}";
            _resources.TryAdd(path, (png ? "image/png" : "image/jpeg", asset.Bytes));
            return path;
        }

        private XElement Picture(TextPicture picture, int? pageNumber = null)
        {
            document.Assets.TryGetValue(picture.AssetId, out var asset);
            string? path = asset is null ? null : RegisterPictureResource(asset);
            string? vector = null;
            if (picture.Svg is { } svg)
            {
                vector = $"Pictures/{svg.ContentId:N}.svg";
                _resources.TryAdd(vector, (SvgImageAsset.MediaType, svg.Bytes));
            }
            string? link = TextPictureLinks.Normalize(picture.LinkTarget);
            if (link is not null && !Uri.TryCreate(link, UriKind.Absolute, out _)) link = "../" + link;
            var frame = new XElement(Draw + "frame", XmlId(picture.Id), Attribute(Draw + "name", IdentityPrefix + picture.Id.ToString("N")),
                Attribute(Text + "anchor-type", "as-char"), LengthAttribute(Svg + "width", picture.Width),
                LengthAttribute(Svg + "height", picture.Height),
                link is null ? null : Image(link, picture.IsSvgLink ? SvgImageAsset.MediaType : null),
                vector is null ? null : Image(vector, SvgImageAsset.MediaType), path is null ? null : Image(path),
                picture.AlternateText.Length == 0 ? null : new XElement(Svg + "desc", picture.AlternateText));
            return PictureLayout(picture, frame, asset, pageNumber);

            static XElement Image(string target, string? media = null) => new(Draw + "image", Attribute(Link + "href", target),
                Attribute(Draw + "mime-type", media), Attribute(Link + "type", "simple"),
                Attribute(Link + "show", "embed"), Attribute(Link + "actuate", "onLoad"));
        }
    }

    private static IEnumerable<object> WhiteText(string text)
    {
        int index = 0;
        while (index < text.Length)
        {
            int first = index;
            char character = text[index++];
            if (character == ' ')
            {
                while (index < text.Length && text[index] == ' ') index++;
                yield return new XElement(Text + "s", index - first > 1 ? Attribute(Text + "c", index - first) : null);
            }
            else if (character == '\t') yield return new XElement(Text + "tab");
            else if (Break(character))
            {
                if (character == '\r' && index < text.Length && text[index] == '\n') index++;
                yield return new XElement(Text + "line-break");
            }
            else
            {
                while (index < text.Length && text[index] is not (' ' or '\t') && !Break(text[index])) index++;
                yield return text[first..index];
            }
        }

        static bool Break(char character) => character is '\r' or '\n' or TextParagraphPagination.PageBreak or TextColumnLayout.Break;
    }
}
