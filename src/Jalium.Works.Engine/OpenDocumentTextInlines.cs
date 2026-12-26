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

        private TextParagraph ReadInlines(XElement source, TextParagraph paragraph, Properties basis, bool allowFloatingPictures,
            ImmutableArray<RunningTextPart>.Builder? band = null)
        {
            var runs = ImmutableArray.CreateBuilder<TextRun>();
            var links = ImmutableArray.CreateBuilder<ParagraphLink>();
            var bookmarks = ImmutableArray.CreateBuilder<ParagraphBookmark>();
            List<TextPhoneticGuide>? guides = null;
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
            var result = paragraph with
            {
                Runs = runs.Count == 0 ? [new TextRun("")] : runs.ToImmutable(),
                Links = links.ToImmutable(), Bookmarks = [.. bookmarks.OrderBy(item => item.Start)]
            };

            return guides is null ? result : TextPhoneticGuides.Import(result, guides, GuideLoss);

            void Walk(XElement parent, Properties properties, string? characterStyle, bool linked, int depth)
            {
                if (depth > 48) throw new InvalidDataException("ODT 行内内容超出嵌套预算。");
                bool directEmphasis = (parent.Name == Text + "span" || parent.Name == Text + "a") &&
                    Attr(parent, Text + "style-name") is { } nativeName && !_characterNames.ContainsKey(nativeName) &&
                    _styles.Definition("text", nativeName)?.Element(Style + "text-properties")?.Attribute(Style + "text-emphasize") is not null;
                var format = Format(properties, characterStyle, linked, directEmphasis);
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
                        Emit(new string(' ', Repeat(child, Text + "c",
                            (band is null ? DocumentValidation.MaximumParagraphCharacters : RunningPageText.MaximumLength) - length)), format);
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
                    else if (band is not null && (child.Name == Text + "page-number" || child.Name == Text + "page-count"))
                    {
                        if (Attr(child, Text + "select-page") is not (null or "current") ||
                            Attr(child, Text + "page-adjust") is not (null or "0") ||
                            Attr(child, Style + "num-format") is not (null or "1"))
                        {
                            Loss("ODT-PAGE-BAND-FIELD", "页眉页脚", "使用特殊偏移或编号格式的页码域按缓存结果读取。");
                            ReadLiteral(child.Value, format);
                            continue;
                        }
                        Space();
                        Flush();
                        var field = child.Name.LocalName == "page-number" ? RunningField.PageNumber : RunningField.PageCount;
                        band.Add(new(field) { Format = format == new TextFormat() ? null : format });
                        length += field == RunningField.PageNumber ? 6 : 10;
                        if (length > RunningPageText.MaximumLength) throw new InvalidDataException("ODT 页眉页脚超出文字预算。");
                        emitted = true;
                    }
                    else if (child.Name == Text + "span" || child.Name == Text + "a")
                    {
                        string? native = Attr(child, Text + "style-name");
                        string? named = NamedAncestor("text", native) ?? characterStyle;
                        var inline = _styles.Get("text", native, defaults: false).Over(properties);
                        bool link = child.Name == Text + "a" && !linked;
                        if (link && band is not null)
                            Loss("ODT-PAGE-BAND", "页眉页脚", "页眉页脚中的链接保留其显示文字。");
                        if (link) Space();
                        int start = length;
                        Walk(child, inline, named, linked || link, depth + 1);
                        if (link && band is null && length > start)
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
                    else if (child.Name == Text + "ruby")
                    {
                        Space();
                        int start = length;
                        var basisElements = child.Elements(Text + "ruby-base");
                        foreach (var element in basisElements)
                            Walk(element, properties, characterStyle, linked, depth + 1);
                        if (band is null && length > start && basisElements.Take(2).Count() == 1 &&
                            guides?.Count != TextPhoneticGuides.MaximumPerParagraph &&
                            ReadGuide(child, start, length - start) is { } guide)
                            (guides ??= []).Add(guide);
                        else GuideLoss();
                    }
                    else if (band is not null)
                    {
                        Loss("ODT-PAGE-BAND", "页眉页脚", "部分页眉页脚对象需要原文件保留。");
                        if (child.Name.Namespace == Text && child.Name.LocalName is not ("note" or "change" or "change-start" or "change-end"))
                            ReadLiteral(child.Value, format);
                    }
                    else if (child.Name == Text + "note")
                    {
                        Space();
                        emitted |= ReadNote(child, paragraph.Id, length);
                    }
                    else if (child.Name == Draw + "frame")
                    {
                        if (ReadPicture(child, allowFloatingPictures) is not { } picture) continue;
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
                        if (child.Name.Namespace == Text && child.Name.LocalName is not ("change" or "change-start" or "change-end"))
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

            TextFormat Format(Properties properties, string? characterStyle, bool linked, bool directEmphasis)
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
                    Emphasis = !directEmphasis && desired.Emphasis == inherited.Emphasis ? null : desired.Emphasis,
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
                if (band is not null && length > RunningPageText.MaximumLength)
                    throw new InvalidDataException("ODT 页眉页脚超出文字预算。");
                if (bufferFormat != format) Flush();
                bufferFormat = format;
                buffer.Append(text);
                emitted = true;
            }

            void Flush()
            {
                if (buffer.Length == 0) return;
                if (band is null) runs.Add(new(buffer.ToString(), bufferFormat!));
                else band.Add(new(RunningField.Text, buffer.ToString())
                {
                    Format = bufferFormat == new TextFormat() ? null : bufferFormat
                });
                buffer.Clear();
            }
        }

        private readonly Dictionary<string, SvgImageAsset?> _svgParts = new(StringComparer.Ordinal);

        private TextPicture? ReadPicture(XElement frame, bool allowFloating, bool fixedPage = false)
        {
            RasterAsset? asset = null;
            SvgImageAsset? svg = null;
            string? target = null;
            bool svgLink = false;
            foreach (var image in frame.Elements(Draw + "image"))
            {
                if (Attr(image, Link + "href") is not { Length: > 0 } href) continue;
                bool vector = Attr(image, Draw + "mime-type") == SvgImageAsset.MediaType || SvgImageAsset.IsSvgPath(href);
                if (OpenDocumentPackage.ResourcePath(href) is { } path)
                {
                    if (vector) svg ??= ReadPictureSvg(path);
                    else asset ??= ReadPictureAsset(path);
                }
                else if (target is null)
                {
                    while (href.StartsWith("./", StringComparison.Ordinal)) href = href[2..];
                    // The first parent segment escapes the root of the package.
                    if (href.StartsWith("../", StringComparison.Ordinal))
                        target = TextPictureLinks.Normalize(href[3..]);
                    else if (Uri.TryCreate(href, UriKind.Absolute, out _))
                        target = TextPictureLinks.Normalize(href);
                    svgLink = target is not null && vector;
                }
            }
            if (svg is not null && target is not null && !svgLink)
            {
                Loss("ODT-PICTURE-ALTERNATIVE", "图片", "不同格式的外部和嵌入图片同时出现。保留首选图片来源。");
                svg = null;
            }
            if (asset is null && target is null && svg is null)
            {
                Loss("ODT-PICTURE", "图片", "找不到受支持的图片资源或外部链接。");
                return null;
            }
            if (++_pictureId > TextPictures.MaximumPictures) throw new InvalidDataException("ODT 图片数量超出预算。");
            if (asset is not null) AddPictureAsset(asset);
            double width = Math.Clamp(Length(Attr(frame, Svg + "width"), (svg?.Width ?? asset?.PixelWidth ?? 96) * .75), .01, 14_400);
            double height = Math.Clamp(Length(Attr(frame, Svg + "height"), (svg?.Height ?? asset?.PixelHeight ?? 64) * .75), .01, 14_400);
            string alternative = frame.Element(Svg + "desc")?.Value ?? frame.Element(Svg + "title")?.Value ?? "";
            var picture = new TextPicture(Id(frame, $"picture:{_pictureId}"), asset?.Id ?? Guid.Empty, width, height,
                AlternateText: alternative.Length > 4096 ? alternative[..4096] : alternative)
            { LinkTarget = target, Svg = svg, IsSvgLink = svgLink };
            return ReadPictureLayout(frame, picture, asset, allowFloating, fixedPage);
        }

        private SvgImageAsset? ReadPictureSvg(string path)
        {
            if (_svgParts.TryGetValue(path, out var asset)) return asset;
            if (package.Resource(path, SvgImageAsset.MaximumBytes) is { } bytes)
            {
                try { asset = SvgImageAsset.Read(bytes); }
                catch (InvalidDataException error) { Loss("ODT-SVG-UNSUPPORTED", path, error.Message); }
            }
            _svgParts[path] = asset;
            return asset;
        }

        private void AddPictureAsset(RasterAsset asset)
        {
            if (!_assets.TryAdd(asset.Id, asset)) return;
            _assetBytes += asset.Bytes.Length;
            if (_assets.Count > 2000 || _assetBytes > RasterAsset.MaximumTotalBytes)
                throw new InvalidDataException("ODT 图片资产超出读取预算。");
        }

        private RasterAsset? ReadPictureAsset(string path)
        {
            if (_rasterParts.TryGetValue(path, out var asset)) return asset;
            if (package.Resource(path, RasterAsset.MaximumImageBytes) is { } data)
            {
                try { asset = RasterAsset.Read(data); }
                catch (Exception error) when (error is InvalidDataException or NotSupportedException) { }
            }
            _rasterParts[path] = asset;
            return asset;
        }
    }

    private static bool White(char character) => character is ' ' or '\t' or '\r' or '\n';
}
