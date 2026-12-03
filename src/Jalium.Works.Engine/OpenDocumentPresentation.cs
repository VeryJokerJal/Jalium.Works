using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    internal const string MediaType = "application/vnd.oasis.opendocument.presentation";
    private const string Version = "1.3";
    private const string ManifestPath = "META-INF/manifest.xml";
    private const int MaximumMasters = 128;
    private const string NamespacePrefix = "urn:oasis:names:tc:opendocument:xmlns:";
    private static readonly XNamespace Office = NamespacePrefix + "office:1.0", Draw = NamespacePrefix + "drawing:1.0",
        Style = NamespacePrefix + "style:1.0", Text = NamespacePrefix + "text:1.0", Table = NamespacePrefix + "table:1.0",
        Presentation = NamespacePrefix + "presentation:1.0", Svg = NamespacePrefix + "svg-compatible:1.0",
        Fo = NamespacePrefix + "xsl-fo-compatible:1.0", Manifest = NamespacePrefix + "manifest:1.0",
        Animation = NamespacePrefix + "animation:1.0", Smil = NamespacePrefix + "smil-compatible:1.0",
        Script = NamespacePrefix + "script:1.0", Link = "http://www.w3.org/1999/xlink";

    internal static (OfficeDocument, DocumentFormat, ImmutableArray<CompatibilityNotice>, bool)
        Read(OpenDocumentPackage package, string identity, CancellationToken token)
    {
        var content = package.Xml("content.xml") ?? throw new InvalidDataException("ODP 缺少 content.xml。");
        if (content.Name != Office + "document-content" ||
            content.Element(Office + "body")?.Element(Office + "presentation") is not { } deck)
            throw new InvalidDataException("ODP 缺少有效的演示文稿正文。");
        var reader = new Reader(package, identity, content, package.Xml("styles.xml"), token);
        var document = reader.Read(deck);
        DocumentValidation.Validate(document);
        return (document, DocumentFormat.Odp, reader.Notices, true);
    }

    private sealed partial class Reader(OpenDocumentPackage package, string identity, XElement content, XElement? styles, CancellationToken token)
    {
        private readonly OpenDocumentPackage _package = package;
        private readonly CancellationToken _token = token;
        private readonly StyleCatalog _styles = new(styles, content);
        private readonly StyleCatalog _masterStyles = new(styles, null);
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        private readonly HashSet<(string Code, string Location)> _noticeKeys = [];
        private readonly Dictionary<string, Guid?> _targets = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _usedIds = [];
        private readonly Dictionary<string, RasterAsset?> _pictures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SlideVisualAsset?> _vectors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SlideMediaAsset?> _mediaParts = new(StringComparer.Ordinal);
        private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        private readonly ImmutableDictionary<Guid, SlideVisualAsset>.Builder _visuals = ImmutableDictionary.CreateBuilder<Guid, SlideVisualAsset>();
        private readonly ImmutableDictionary<Guid, SlideMediaAsset>.Builder _media = ImmutableDictionary.CreateBuilder<Guid, SlideMediaAsset>();
        private long _imageBytes, _visualBytes, _mediaBytes, _tableCells;

        internal ImmutableArray<CompatibilityNotice> Notices => _notices.ToImmutable();

        private void Loss(string code, string location, string message)
        {
            if (_noticeKeys.Add((code, location)))
                _notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }

        internal PresentationDocument Read(XElement deck)
        {
            if (Value(content, Office + "version") is not (null or "1.0" or "1.1" or "1.2" or Version))
                Loss("ODP-VERSION", "OpenDocument", "编辑另存将以 ODF 1.3 写入，源版本的扩展内容可能丢失。");

            var pages = deck.Elements(Draw + "page").Take(2_001).ToArray();
            if (pages.Length is 0 or > 2_000) throw new InvalidDataException("ODP 的幻灯片数量超出支持范围。");
            var pageIds = new Guid[pages.Length];
            for (int index = 0; index < pages.Length; index++)
            {
                var page = pages[index];
                pageIds[index] = Identity(page, $"slide:{index}", "works-slide-");
                foreach (var key in new[] { Value(page, Draw + "name"), Value(page, Draw + "id"), Value(page, XNamespace.Xml + "id") }.Distinct())
                {
                    if (string.IsNullOrEmpty(key)) continue;
                    if (!_targets.TryAdd(key, pageIds[index])) _targets[key] = null;
                }
            }

            var masterElements = Catalog(styles?.Element(Office + "master-styles"), Style + "master-page");
            if (masterElements.Count > MaximumMasters) throw new InvalidDataException("ODP 超出母版数量预算。");
            string? fallbackMaster = masterElements.Keys.FirstOrDefault();
            var dimensions = new PresentationPageSize(960, 540);
            bool foundSize = false;
            var masters = ImmutableArray.CreateBuilder<SlideMasterDesign>();
            var layouts = ImmutableArray.CreateBuilder<SlideLayoutDesign>();
            var bindings = new Dictionary<string, SlideDesignBinding>(StringComparer.Ordinal);
            Guid themeId = StableIds.From(identity, "theme");
            foreach (var (name, master) in masterElements)
            {
                _token.ThrowIfCancellationRequested();
                string location = $"母版 {name}";
                Guid masterId = StableIds.From(identity, "master:" + name), layoutId = StableIds.From(identity, "layout:" + name);
                var properties = _masterStyles.Get("drawing-page", Value(master, Draw + "style-name"));
                var objects = ReadObjects(master, _masterStyles, location, "master:" + name, skipPlaceholders: true);
                var artwork = SlideObjectTree.Project(objects).Where(item => item.Kind is
                    SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or SlideObjectKind.Line or SlideObjectKind.Image)
                    .Select(item => item with { ClickAction = null }).ToImmutableArray();
                if (objects.Any(item => item.Group is not null || item.ClickAction is not null) ||
                    artwork.Length != SlideObjectTree.Project(objects).Count())
                    Loss("ODP-MASTER-ARTWORK", location, "母版中部分组合、嵌入对象或动作会在另存时简化。");
                var background = Background(properties, location);
                string display = Value(master, Style + "display-name") ?? name;
                if (!SlideObjectTree.ValidName(display)) display = "OpenDocument";
                masters.Add(new SlideMasterDesign(masterId, display, themeId, [], background) { Artwork = artwork });
                layouts.Add(new(layoutId, display, masterId, []));
                bindings.Add(name, new(layoutId));
            }
            var layoutElements = Catalog(styles?.Element(Office + "automatic-styles"), Style + "page-layout");
            foreach (var item in Catalog(content.Element(Office + "automatic-styles"), Style + "page-layout"))
                layoutElements[item.Key] = item.Value;

            var slides = ImmutableArray.CreateBuilder<Slide>(pages.Length);
            for (int index = 0; index < pages.Length; index++)
            {
                _token.ThrowIfCancellationRequested();
                var page = pages[index];
                string location = $"幻灯片 {index + 1}";
                string? masterName = Value(page, Draw + "master-page-name") ?? fallbackMaster;
                XElement? master = masterName is null ? null : masterElements.GetValueOrDefault(masterName);
                string? sizeName = Value(master, Style + "page-layout-name");
                var size = (sizeName is null ? layoutElements.Values.FirstOrDefault() : layoutElements.GetValueOrDefault(sizeName))
                    ?.Element(Style + "page-layout-properties");
                var pageSize = new PresentationPageSize(Length(Value(size, Fo + "page-width")), Length(Value(size, Fo + "page-height")));
                if (pageSize.IsValid)
                {
                    if (!foundSize) { dimensions = pageSize; foundSize = true; }
                    else if (Math.Abs(dimensions.Width - pageSize.Width) > .02 || Math.Abs(dimensions.Height - pageSize.Height) > .02)
                        Loss("ODP-PAGE-SIZE", location, "演示文稿采用统一页面尺寸。此页的独立页面尺寸会丢失。");
                }
                else if (masterName is not null || size is not null)
                    Loss("ODP-PAGE-SIZE", location, "此页的页面尺寸无法映射到演示文稿画布。");
                var properties = _styles.Get("drawing-page", Value(page, Draw + "style-name"));
                if (new[] { "header", "footer", "page-number", "date-time" }.Any(field =>
                    True(properties[Presentation + ("display-" + field)]) && master?.Elements(Draw + "frame").Any(frame =>
                        Value(frame, Presentation + "class") == field) == true))
                    Loss("ODP-MASTER-FIELDS", location, "母版动态日期、页眉、页脚或页码字段仅随源文件保留。");
                var background = Background(properties, location);
                var binding = masterName is null ? null : bindings.GetValueOrDefault(masterName);
                if (binding is not null)
                    binding = binding with { Background = background, ShowMasterArtwork = !False(properties[Presentation + "background-objects-visible"]) };
                else if (masterName is not null)
                    Loss("ODP-MASTER", location, "此页引用的母版缺失。");
                string notes = ReadNotes(page.Element(Presentation + "notes"), location);
                slides.Add(new Slide(pageIds[index], background?.Value ?? "#FFFFFF",
                    ReadObjects(page, _styles, location, $"slide:{index}", master: master), notes,
                    properties[Presentation + "visibility"] == "hidden")
                {
                    Design = binding, Transition = ReadTransition(page, properties, location)
                });
            }

            if (deck.Elements().Any(element => element.Name != Draw + "page" && element.Name != Presentation + "settings") ||
                deck.Element(Presentation + "settings") is { HasAttributes: true } or { HasElements: true })
                Loss("ODP-SHOW-SETTINGS", "放映设置", "自定义放映、页脚声明或其他演示设置仅随源文件保留。");
            if (_package.Xml("meta.xml")?.Element(Office + "meta") is { } meta &&
                meta.Elements().Any(item => item.Name.LocalName is "title" or "subject" or "description" or "keyword" or "user-defined"))
                Loss("ODP-METADATA", "文档属性", "文档属性中的标题、主题、关键字或自定义字段仅随源文件保留。");
            _package.MarkRead("settings.xml");
            _package.MarkRead("Thumbnails/thumbnail.png");
            foreach (string path in _package.Unread.Take(16))
            {
                if (path.StartsWith("META-INF/", StringComparison.Ordinal) && path.Contains("signatures", StringComparison.OrdinalIgnoreCase))
                    Loss("ODP-SIGNATURE", "数字签名", "编辑另存为新文件时不会复制源文件的数字签名。");
                else
                    Loss("ODP-PART", path, "此包部件未映射到可编辑内容，仅随源文件保留。");
            }
            var design = masters.Count == 0 ? null : new PresentationDesign(
                [new SlideThemeDesign(themeId, "OpenDocument", SlideDesignProjection.DefaultColors)], masters.ToImmutable(), layouts.ToImmutable());
            var projection = design is null ? slides.MoveToImmutable() : new SlideDesignProjection(design).Resolve(slides.MoveToImmutable(), dimensions.Width);
            return new PresentationDocument(StableIds.From("odp", identity), projection, dimensions.Width, dimensions.Height)
            {
                Assets = _assets.ToImmutable(), VisualAssets = _visuals.ToImmutable(), MediaAssets = _media.ToImmutable(), Design = design
            };
        }

        private Guid Identity(XElement node, string key, string prefix)
        {
            string? xmlId = Value(node, XNamespace.Xml + "id");
            if (xmlId?.StartsWith(prefix, StringComparison.Ordinal) == true &&
                Guid.TryParseExact(xmlId.AsSpan(prefix.Length), "N", out var candidate) && candidate != Guid.Empty && _usedIds.Add(candidate))
                return candidate;
            var generated = StableIds.From(identity, key);
            if (!_usedIds.Add(generated)) throw new InvalidDataException("ODP 包含重复的对象标识。");
            return generated;
        }

        private SlidePaint? Background(Properties properties, string location)
        {
            if (ReadFill(properties, location) is { } color) return new(color);
            return False(properties[Presentation + "background-visible"]) ? new("#FFFFFF") : null;
        }
    }

    private static Dictionary<string, XElement> Catalog(XElement? container, XName type)
    {
        var entries = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var item in container?.Elements(type) ?? [])
            if (Value(item, Style + "name") is { Length: > 0 } name) entries.TryAdd(name, item);
        return entries;
    }

    private static string? Value(XElement? element, XName attribute) => (string?)element?.Attribute(attribute);
    private static bool True(string? value) => value is "true" or "1";
    private static bool False(string? value) => value is "false" or "0";
    private static double Number(string? value, double fallback = 0) => double.TryParse(value, NumberStyles.Float,
        CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : fallback;
    private static int Integer(string? value, int fallback = 0) => int.TryParse(value, NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var number) ? number : fallback;
    private static double Length(string? raw, double fallback = 0)
    {
        if (raw is null) return fallback;
        string value = raw.Trim();
        if (value.Length > 2)
        {
            double factor = value[^2..] switch { "in" => 72, "cm" => 72 / 2.54, "mm" => 72 / 25.4, "pt" => 1, "pc" => 12, "px" => .75, _ => 0 };
            if (factor != 0) return Number(value[..^2], fallback / factor) * factor;
        }
        return Number(value, fallback);
    }

    private static double? Ratio(string? value) =>
        value?.EndsWith('%') == true && Number(value[..^1], double.NaN) is var amount && double.IsFinite(amount) ? amount / 100 : null;
    private static string? Color(string? raw) => SlideDesignProjection.IsRgb(raw) ? raw!.ToUpperInvariant() : null;
    private static string Point(double value) => value.ToString("0.######", CultureInfo.InvariantCulture) + "pt";
    private static string Decimal(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);
}
