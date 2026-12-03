using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private sealed partial class Reader
    {
        private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        private readonly Dictionary<string, RasterAsset?> _rasterParts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _bookmarkNames = new(StringComparer.Ordinal);
        private long _assetBytes;

        private TextParagraph ReadInlines(XElement source, TextParagraph paragraph, Properties basis)
        {
            var runs = ImmutableArray.CreateBuilder<TextRun>();
            var links = ImmutableArray.CreateBuilder<ParagraphLink>();
            var bookmarks = ImmutableArray.CreateBuilder<ParagraphBookmark>();
            var openMarks = new Dictionary<string, int>(StringComparer.Ordinal);
            var buffer = new StringBuilder();
            var baseline = _styleResolver.ForParagraph(paragraph);
            TextFormat? bufferFormat = null, pendingSpace = null;
            int length = 0;
            bool emitted = false;
            Walk(source, basis, null, false, 0);
            Flush();
            foreach (var (name, start) in openMarks)
            {
                Bookmark(name, start, 0);
                Loss("ODT-BOOKMARK-RANGE", "书签", "跨段或未闭合的书签仅保留其起点。");
            }
            return paragraph with
            {
                Runs = runs.Count == 0 ? [new TextRun("")] : runs.ToImmutable(),
                Links = links.ToImmutable(), Bookmarks = [.. bookmarks.OrderBy(item => item.Start)]
            };

            void Walk(XElement parent, Properties properties, string? characterStyle, bool linked, int depth)
            {
                if (depth > 48) throw new InvalidDataException("ODT 行内内容超出嵌套预算。");
                var format = Format(properties, characterStyle, linked);
                foreach (var node in parent.Nodes())
                {
                    token.ThrowIfCancellationRequested();
                    if (node is XText raw)
                    {
                        ReadLiteral(raw.Value, format);
                        continue;
                    }
                    if (node is not XElement child || child.Name == Text + "soft-page-break") continue;
                    if (child.Name == Text + "s")
                    {
                        Space();
                        Emit(new string(' ', Repeat(child, Text + "c", DocumentValidation.MaximumParagraphCharacters - length)), format);
                    }
                    else if (child.Name == Text + "tab")
                    {
                        pendingSpace = null;
                        Emit("\t", format);
                    }
                    else if (child.Name == Text + "line-break")
                    {
                        pendingSpace = null;
                        Emit("\n", format);
                        emitted = false;
                    }
                    else if (child.Name == Text + "span" || child.Name == Text + "a")
                    {
                        string? native = Attr(child, Text + "style-name");
                        string? named = NamedAncestor("text", native) ?? characterStyle;
                        var inline = _styles.Get("text", native, defaults: false).Over(properties);
                        bool link = child.Name == Text + "a" && !linked;
                        if (link) Space();
                        int start = length;
                        Walk(child, inline, named, linked || link, depth + 1);
                        if (link && length > start)
                        {
                            string? address = Attr(child, Link + "href");
                            TextLinkKind kind = address?.StartsWith('#') == true ? TextLinkKind.Bookmark : TextLinkKind.External;
                            string target = kind == TextLinkKind.Bookmark ? Uri.UnescapeDataString(address![1..]) : address ?? "";
                            string? tip = Attr(child, Link + "title");
                            if (TextNavigation.ValidTarget(kind, target, null, tip) && links.Count < TextNavigation.MaximumPerParagraph)
                                links.Add(new(StableIds.From(paragraph.Id.ToString("N"), $"link:{links.Count}"), start, length - start, kind, target, tip));
                            else Loss("ODT-LINK", "正文链接", "部分链接目标无法安全地映射到可编辑链接。");
                        }
                    }
                    else if (child.Name == Draw + "frame")
                    {
                        if (ReadPicture(child) is not { } picture) continue;
                        Space();
                        Flush();
                        runs.Add(TextRun.FromPicture(picture));
                        emitted = true;
                    }
                    else if (child.Name == Text + "bookmark" || child.Name == Text + "bookmark-start" || child.Name == Text + "bookmark-end")
                    {
                        Space();
                        string name = Attr(child, Text + "name") ?? "";
                        if (child.Name == Text + "bookmark") Bookmark(name, length, 0);
                        else if (child.Name == Text + "bookmark-start" && openMarks.Count < TextNavigation.MaximumPerParagraph &&
                            openMarks.TryAdd(name, length)) { }
                        else if (child.Name == Text + "bookmark-end" && openMarks.Remove(name, out int start))
                            Bookmark(name, start, length - start);
                        else Loss("ODT-BOOKMARK-RANGE", "书签", "部分跨段或重复的书签只能保留在原件中。");
                    }
                    else
                    {
                        Loss("ODT-INLINE", child.Name.LocalName, "此行内对象需要原件保留其原生语义。");
                        if (child.Name.Namespace == Text && child.Name.LocalName is not ("note" or "ruby" or "change" or "change-start" or "change-end"))
                            ReadLiteral(child.Value, format);
                    }
                }
            }

            void Bookmark(string name, int start, int count)
            {
                if (!TextNavigation.IsBookmarkName(name) || _bookmarkNames.Count >= TextNavigation.MaximumBookmarkCount ||
                    bookmarks.Count >= TextNavigation.MaximumPerParagraph || !_bookmarkNames.Add(name))
                {
                    Loss("ODT-BOOKMARK", "书签", "部分书签名称无效或重复，重建时会省略。");
                    return;
                }
                bookmarks.Add(new(StableIds.From(paragraph.Id.ToString("N"), $"bookmark:{name}"), name, start, count));
            }

            TextFormat Format(Properties properties, string? characterStyle, bool linked)
            {
                if (properties[Fo + "background-color"] is not (null or "transparent") ||
                    properties[Style + "text-line-through-style"] is not (null or "none") ||
                    properties[Style + "text-position"] is { } position && position is not ("0%" or "0% 100%") ||
                    properties[Fo + "letter-spacing"] is { } spacing && spacing != "normal" && Length(spacing, 0) != 0 ||
                    properties[Style + "text-underline-style"] is not (null or "none" or "solid") ||
                    properties[Style + "text-underline-type"] == "double")
                    Loss("ODT-TEXT-FORMAT", "字符格式", "部分高亮、删除线、上下标、字距或下划线样式需要原件保留。");
                var desired = StyleProperties(properties);
                var inherited = _styleResolver.EffectiveRun(new TextFormat { CharacterStyleId = characterStyle }, baseline, linked);
                return new(desired.Font == inherited.Font ? null : desired.Font,
                    desired.PointSize == inherited.PointSize ? null : desired.PointSize,
                    desired.Color == inherited.Color ? null : desired.Color,
                    desired.Bold == true && !inherited.Bold, desired.Italic == true && !inherited.Italic,
                    desired.Underline == true && !inherited.Underline)
                {
                    CharacterStyleId = characterStyle, Fonts = desired.Fonts == inherited.Fonts ? null : desired.Fonts,
                    ExplicitOverrides = (desired.Bold == false && inherited.Bold ? TextFormatOverride.Bold : TextFormatOverride.None) |
                        (desired.Italic == false && inherited.Italic ? TextFormatOverride.Italic : TextFormatOverride.None) |
                        (desired.Underline == false && inherited.Underline ? TextFormatOverride.Underline : TextFormatOverride.None)
                };
            }

            void ReadLiteral(string raw, TextFormat format)
            {
                int index = 0;
                while (index < raw.Length)
                {
                    if (White(raw[index]))
                    {
                        if (emitted) pendingSpace ??= format;
                        index++;
                        continue;
                    }
                    Space();
                    int start = index++;
                    while (index < raw.Length && !White(raw[index])) index++;
                    Emit(raw.AsSpan(start, index - start), format);
                }
            }

            void Space()
            {
                if (pendingSpace is { } whitespace) Emit(" ", whitespace);
                pendingSpace = null;
            }

            void Emit(ReadOnlySpan<char> text, TextFormat format)
            {
                _characters += text.Length;
                length += text.Length;
                if (_characters > DocumentValidation.MaximumParagraphCharacters)
                    throw new InvalidDataException("ODT 超出正文文字预算。");
                if (bufferFormat != format) Flush();
                bufferFormat = format;
                buffer.Append(text);
                emitted = true;
            }

            void Flush()
            {
                if (buffer.Length == 0) return;
                runs.Add(new(buffer.ToString(), bufferFormat!));
                buffer.Clear();
            }
        }

        private TextPicture? ReadPicture(XElement frame)
        {
            string? href = Attr(frame.Element(Draw + "image"), Link + "href");
            if (OpenDocumentPackage.ResourcePath(href) is not { } path)
            {
                Loss("ODT-PICTURE", "图片", "仅可将包内 PNG 或 JPEG 映射为可编辑图片。");
                return null;
            }
            if (!_rasterParts.TryGetValue(path, out var asset))
            {
                var data = package.Resource(path, RasterAsset.MaximumImageBytes);
                if (data is not null)
                {
                    try { asset = RasterAsset.Read(data); }
                    catch (InvalidDataException) { asset = null; }
                }
                _rasterParts[path] = asset;
            }
            if (asset is null)
            {
                Loss("ODT-PICTURE", path, "图片资源无法识别为受支持的 PNG 或 JPEG。");
                return null;
            }
            if (++_pictureId > TextPictures.MaximumPictures) throw new InvalidDataException("ODT 图片数量超出预算。");
            if (_assets.TryAdd(asset.Id, asset) && (_assetBytes += asset.Bytes.Length) > RasterAsset.MaximumTotalBytes)
                throw new InvalidDataException("ODT 图片资产超出读取预算。");
            if (Attr(frame, Text + "anchor-type") is not (null or "as-char") || Attr(frame, Draw + "transform") is not null ||
                _styles.Get("graphic", Attr(frame, Draw + "style-name"))[Fo + "clip"] is not (null or "auto"))
                Loss("ODT-PICTURE-POSITION", "图片", "浮动锚点、裁剪或变换将映射为行内图片。");
            double width = Math.Clamp(Length(Attr(frame, Svg + "width"), asset.PixelWidth * .75), .01, 14_400);
            double height = Math.Clamp(Length(Attr(frame, Svg + "height"), asset.PixelHeight * .75), .01, 14_400);
            string alternative = frame.Element(Svg + "desc")?.Value ?? frame.Element(Svg + "title")?.Value ?? "";
            return new TextPicture(Id(frame, $"picture:{_pictureId}"), asset.Id, width, height,
                AlternateText: alternative.Length > 4096 ? alternative[..4096] : alternative);
        }
    }

    private static bool White(char character) => character is ' ' or '\t' or '\r' or '\n';
}
