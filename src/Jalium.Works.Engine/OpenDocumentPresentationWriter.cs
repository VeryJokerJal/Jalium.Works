using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private static readonly XNamespace Events = "http://www.w3.org/2001/xml-events";

    internal static byte[] Write(PresentationDocument document, CancellationToken token)
    {
        using var target = new MemoryStream();
        using (var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var mime = zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())
                mime.Write(Encoding.ASCII.GetBytes(MediaType));
            new Writer(document, zip, token).Write();
        }
        return target.ToArray();
    }

    private sealed partial class Writer(PresentationDocument document, ZipArchive zip, CancellationToken token)
    {
        private const string DefaultMaster = "Master";
        private readonly StyleWriter _contentStyles = new();
        private readonly StyleWriter _masterStyles = new();
        private readonly SortedDictionary<string, (string Media, ImmutableArray<byte> Bytes)> _resources = new(StringComparer.Ordinal);
        private readonly Dictionary<(Guid Layout, bool ShowArtwork), string> _exportedMasters = [];
        private readonly List<XElement> _masters = [];
        private readonly Dictionary<Guid, string> _pageNames = document.Slides.Select((slide, index) => (slide.Id, Name: $"Slide {index + 1}"))
            .ToDictionary(entry => entry.Id, entry => entry.Name);

        private readonly Dictionary<Guid, Guid> _sectionStarts = PresentationZooms.SectionStarts(document);
        private const string HiddenObjectLayer = "JaliumWorksHiddenObjects";
        private bool _hasHiddenObjectLayer;

        internal void Write()
        {
            var projection = document.Design is { } catalog ? new SlideDesignProjection(catalog) : null;
            var slides = new List<XElement>(document.Slides.Length);
            bool needsDefaultMaster = false;
            foreach (var slide in document.Slides)
            {
                token.ThrowIfCancellationRequested();
                string? master = slide.Design is { } binding && projection is not null ? ExportMaster(binding.LayoutId, binding.ShowMasterArtwork, projection) : null;
                needsDefaultMaster |= master is null;
                slides.Add(Page(slide, master ?? DefaultMaster, slides.Count + 1, flattenArtwork: master is null && !slide.InheritedArtwork.IsEmpty));
            }
            if (document.Design is { } design && projection is not null)
                foreach (var layout in design.Layouts)
                    _ = ExportMaster(layout.Id, showArtwork: true, projection);
            if (needsDefaultMaster) _masters.Insert(0, Master(DefaultMaster, null, null, []));
            var dates = document.NotesMaster?.Date?.AutomaticDate == true || document.HandoutMaster?.Date?.AutomaticDate == true
                ? new[] { PrintDateDefinition() } : [];
            XmlPart("content.xml", Root("document-content", _contentStyles.Content(dates), PresentationBody(slides)));
            XmlPart("styles.xml", PrintStyles());

            var manifest = new XElement(Manifest + "manifest", new XAttribute(XNamespace.Xmlns + "manifest", Manifest.NamespaceName),
                new XAttribute(Manifest + "version", Version),
                new XElement(Manifest + "file-entry", new XAttribute(Manifest + "full-path", "/"),
                    new XAttribute(Manifest + "media-type", MediaType), new XAttribute(Manifest + "version", Version)),
                Entry("content.xml", "text/xml"), Entry("styles.xml", "text/xml"),
                _resources.Select(resource => Entry(resource.Key, resource.Value.Media)));
            XmlPart(ManifestPath, manifest);
            foreach (var (path, resource) in _resources)
            {
                token.ThrowIfCancellationRequested();
                using var data = zip.CreateEntry(path, CompressionLevel.Optimal).Open();
                data.Write(resource.Bytes.AsSpan());
            }

        }

        private string? ExportMaster(Guid layoutId, bool showArtwork, SlideDesignProjection projection)
        {
            var key = (layoutId, showArtwork);
            if (_exportedMasters.TryGetValue(key, out var existing)) return existing;
            if (_masters.Count == MaximumMasters - 1) return null;
            token.ThrowIfCancellationRequested();
            var layout = document.Design!.Layouts.First(item => item.Id == layoutId);
            var projected = projection.Resolve(new Slide(Guid.Empty, null, [])
            {
                Design = new(layoutId, ShowMasterArtwork: false)
            }, document.Width);
            string name = "Master" + (_masters.Count + 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var artwork = showArtwork ? projection.ResolveArtworkTree(layoutId) : [];
            _masters.Add(Master(name, layout.Name, projected.Background, artwork));
            _exportedMasters.Add(key, name);
            return name;
        }

        private XElement Master(string name, string? label, string? background, ImmutableArray<SlideObject> artwork) => new(Style + "master-page",
            new XAttribute(Style + "name", name), label is null ? null : new XAttribute(Style + "display-name", label),
            new XAttribute(Style + "page-layout-name", "PageSize"),
            background is null ? null : new XAttribute(Draw + "style-name", _masterStyles.Register("drawing-page",
                new XElement(Style + "drawing-page-properties", Paint(background)))),
            artwork.Select(item => Shape(item, _masterStyles, includeIdentity: false)));

        private XElement Page(Slide slide, string master, int number, bool flattenArtwork)
        {
            var transition = slide.Transition;
            string xmlId = "works-slide-" + slide.Id.ToString("N");
            var properties = new XElement(Style + "drawing-page-properties",
                master == DefaultMaster || slide.Design?.Background is not null ? Paint(slide.Background) : null,
                slide.Hidden ? new XAttribute(Presentation + "visibility", "hidden") : null);
            XElement? timeline = null;
            if (transition is not null)
            {
                var effects = TransitionProperties(transition).ToArray();
                properties.Add(effects.Select(effect => new XAttribute(effect)));
                if (effects.Length != 0)
                {
                    properties.Add(new XAttribute(Presentation + "transition-speed",
                        transition.DurationMilliseconds <= 350 ? "fast" : transition.DurationMilliseconds <= 900 ? "medium" : "slow"));
                    timeline = new XElement(Animation + "par", new XAttribute(Smil + "begin", xmlId + ".begin"),
                        new XElement(Animation + "transitionFilter", effects,
                            new XAttribute(Smil + "dur", Decimal(transition.DurationMilliseconds / 1000d) + "s")));
                }
                if (transition.AdvanceAfterMilliseconds is { } advance)
                    properties.Add(new XAttribute(Presentation + "transition-type", "automatic"),
                        new XAttribute(Presentation + "duration", "PT" + Decimal(advance / 1000d) + "S"));
            }
            return new XElement(Draw + "page", new XAttribute(XNamespace.Xml + "id", xmlId), new XAttribute(Draw + "name", _pageNames[slide.Id]),
                new XAttribute(Draw + "master-page-name", master),
                new XAttribute(Draw + "style-name", _contentStyles.Register("drawing-page", properties)),
                flattenArtwork ? slide.InheritedArtwork.Select(item => Shape(item, _contentStyles, includeIdentity: false)) : null,
                slide.Objects.Select(item => Shape(item, _contentStyles)),
                timeline, NotesPage(slide.Notes, number));
        }

        private XElement? Shape(SlideObject item, StyleWriter styles, bool includeIdentity = true, bool hiddenByAncestor = false)
        {
            token.ThrowIfCancellationRequested();
            string? id = includeIdentity ? "works-object-" + item.Id.ToString("N") : null;
            XElement drawing;
            bool hidden = item.Hidden || hiddenByAncestor;
            if (item.Group is { } group)
                drawing = new XElement(Draw + "g", new XAttribute(Draw + "name", group.Name),
                    group.Children.Select(child => Shape(SlideObjectTree.Place(item, child), styles, includeIdentity, hidden)));
            else if (item.Kind == SlideObjectKind.Line)
                drawing = Line(item, styles);
            else
            {
                string? graphic = Graphic(item, styles);
                var geometry = Frame(item.Bounds, item.Rotation, item.FlipHorizontal, item.FlipVertical);
                drawing = item.Kind switch
                {
                    SlideObjectKind.Text => new(Draw + "frame", geometry,
                        new XElement(Draw + "text-box", Paragraphs(item, styles))),
                    SlideObjectKind.Rectangle => new(Draw + "rect", geometry, Paragraphs(item, styles)),
                    SlideObjectKind.Ellipse => new(Draw + "ellipse", geometry, Paragraphs(item, styles)),
                    SlideObjectKind.Table => new(Draw + "frame", geometry, WriteTable(item.Table!, item.Bounds, styles)),
                    SlideObjectKind.Image => new(Draw + "frame", geometry, PictureParts(item)),
                    SlideObjectKind.Media => new(Draw + "frame", geometry, MediaPart(item), PictureParts(item)),
                    _ => new(Draw + "frame", geometry, new XElement(Draw + "text-box",
                        new XElement(Text + "p", Inline(item.Chart?.Title ?? item.AlternateText))))
                };
                if (graphic is not null) drawing.SetAttributeValue(Draw + "style-name", graphic);
                if (item.Media?.Name is { } name) drawing.SetAttributeValue(Draw + "name", name);
                if (item.Kind is SlideObjectKind.Image or SlideObjectKind.Media && !drawing.HasElements) return null;
            }
            if (hidden && item.Group is null)
            {
                _hasHiddenObjectLayer = true;
                drawing.SetAttributeValue(Draw + "layer", HiddenObjectLayer);
            }
            if (item.Name is { } objectName) drawing.SetAttributeValue(Draw + "name", objectName);
            if (id is not null) drawing.SetAttributeValue(XNamespace.Xml + "id", id);
            if (item.AlternateText.Length > 0) drawing.Add(new XElement(Svg + "desc", item.AlternateText));
            return WriteAction(drawing, PresentationZooms.LinkFallback(item.ClickAction, _sectionStarts));
        }

        private string? Graphic(SlideObject item, StyleWriter styles)
        {
            if (item.Kind == SlideObjectKind.Table) return null;
            var properties = new XElement(Style + "graphic-properties", Paint(item.Fill), Stroke(item.Stroke, 1),
                item.Kind == SlideObjectKind.Image && item.PictureOpacity is { } opacity
                    ? new XAttribute(Draw + "opacity", Decimal(opacity * 100) + "%") : null);
            if (item.Kind is SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse)
            {
                var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
                string? writingMode = box.Direction switch
                {
                    SlideTextDirection.EastAsianVertical => "tb-rl",
                    SlideTextDirection.MongolianVertical => "tb-lr",
                    _ => null
                };
                properties.Add(Inset("left", box.LeftInset), Inset("right", box.RightInset),
                    Inset("top", box.TopInset), Inset("bottom", box.BottomInset),
                    writingMode is not null ? new XAttribute(Style + "writing-mode", writingMode) : null,
                    new XAttribute(Draw + "textarea-vertical-align", Anchor(box.Anchor)),
                    new XAttribute(Fo + "wrap-option", box.Wrap ? "wrap" : "no-wrap"),
                    new XAttribute(Draw + (writingMode is not null ? "auto-grow-width" : "auto-grow-height"),
                        box.Fit == SlideTextFit.GrowShape ? "true" : "false"),
                    box.Fit == SlideTextFit.ShrinkText ? new XAttribute(Draw + "fit-to-size", "shrink-to-fit") : null);
                if (box.Columns > 1)
                    properties.Add(new XElement(Style + "columns", new XAttribute(Fo + "column-count", box.Columns),
                        new XAttribute(Fo + "column-gap", Point(box.ColumnGap))));
            }
            return styles.Register("graphic", properties);
        }

        private static XElement Line(SlideObject item, StyleWriter styles)
        {
            var bounds = item.Bounds;
            var start = End(item.FlipHorizontal ? bounds.Width : 0, item.FlipVertical ? bounds.Height : 0);
            var end = End(item.FlipHorizontal ? 0 : bounds.Width, item.FlipVertical ? 0 : bounds.Height);
            return new(Draw + "line", new XAttribute(Draw + "style-name", styles.Register("graphic",
                new XElement(Style + "graphic-properties", Stroke(item.Stroke ?? item.Color, 1.25)))),
                new XAttribute(Svg + "x1", Point(start.X)), new XAttribute(Svg + "y1", Point(start.Y)),
                new XAttribute(Svg + "x2", Point(end.X)), new XAttribute(Svg + "y2", Point(end.Y)));

            (double X, double Y) End(double x, double y)
            {
                var (dx, dy) = SlideObjectTree.Rotate(x - bounds.Width / 2, y - bounds.Height / 2, item.Rotation);
                return (bounds.X + bounds.Width / 2 + dx, bounds.Y + bounds.Height / 2 + dy);
            }
        }

        private IEnumerable<XElement> PictureParts(SlideObject item)
        {
            if (item.Visual is { Kind: SlideVisualKind.Svg, AssetId: var id } && document.VisualAssets.TryGetValue(id, out var vector))
            {
                string path = "Pictures/" + id.ToString("N") + ".svg";
                _resources.TryAdd(path, ("image/svg+xml", vector.Bytes));
                yield return new(Draw + "image", Reference(path));
            }
            if (item.AssetId is not { } rasterId || !document.Assets.TryGetValue(rasterId, out var raster)) yield break;
            yield return new(Draw + "image", Reference(RegisterPicture(raster)));
        }

        private string RegisterPicture(RasterAsset raster)
        {
            bool png = raster.Format == RasterFormat.Png;
            string imagePath = "Pictures/" + raster.Id.ToString("N") + (png ? ".png" : ".jpg");
            _resources.TryAdd(imagePath, (png ? "image/png" : "image/jpeg", raster.Bytes));
            return imagePath;
        }

        private XElement? MediaPart(SlideObject item)
        {
            if (item.Media?.EmbeddedAssetId is not { } id || !document.MediaAssets.TryGetValue(id, out var asset)) return null;
            string path = "Media/" + id.ToString("N") + asset.Extension;
            _resources.TryAdd(path, (asset.ContentType, asset.Bytes));
            return new(Draw + "plugin", Reference(path), new XAttribute(Draw + "mime-type", asset.ContentType));
        }

        private XElement WriteAction(XElement shape, SlideAction? action)
        {
            if (action is null) return shape;
            string? target = action.Kind switch
            {
                SlideActionKind.Slide when action.TargetSlideId is { } id && _pageNames.TryGetValue(id, out var name) => "#" + Uri.EscapeDataString(name),
                SlideActionKind.External when action.TryBrowserTarget(out _) => action.Address,
                _ => null
            };
            if (target is not null) return new(Draw + "a", new XAttribute(Link + "href", target), new XAttribute(Link + "type", "simple"),
                new XAttribute(Link + "show", "replace"), new XAttribute(Link + "actuate", "onRequest"), shape);
            var code = NavigationAction(action.Kind);
            if (code is not null)
                shape.Add(new XElement(Office + "event-listeners",
                    new XElement(Presentation + "event-listener", new XAttribute(Script + "event-name", "dom:click"),
                        new XAttribute(Presentation + "action", code))));
            return shape;
        }

        private void XmlPart(string name, XElement contents)
        {
            token.ThrowIfCancellationRequested();
            using var buffer = new MemoryStream();
            using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
                contents.Save(xml);
            if (buffer.Length > 48 * 1024 * 1024) throw new InvalidDataException("ODP 部件超出写入预算。");
            using var part = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            buffer.WriteTo(part);
        }
    }

    private sealed class StyleWriter
    {
        private readonly Dictionary<(string Family, string Properties), string> _keys = [];
        private readonly List<XElement> _items = [];
        private readonly Dictionary<string, string> _lists = new(StringComparer.Ordinal);

        internal string Register(string family, params XElement[] properties)
        {
            var key = (family, string.Concat(properties.Select(item => item.ToString(System.Xml.Linq.SaveOptions.DisableFormatting))));
            if (_keys.TryGetValue(key, out var existing)) return existing;
            string name = "s" + (_keys.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _keys.Add(key, name);
            _items.Add(new XElement(Style + "style", new XAttribute(Style + "name", name), new XAttribute(Style + "family", family), properties));
            return name;
        }

        internal string List(SlideRichParagraph paragraph, XElement? picture)
        {
            var numbering = SlideNumbering.OpenDocument(paragraph.Numbering) ?? ("1", "", ".");
            var format = picture ?? (paragraph.Bullet == SlideBulletKind.ArabicPeriod
                ? new XElement(Text + "list-level-style-number", new XAttribute(Style + "num-format", numbering.Format),
                    numbering.Prefix.Length != 0 ? new XAttribute(Style + "num-prefix", numbering.Prefix) : null,
                    numbering.Suffix.Length != 0 ? new XAttribute(Style + "num-suffix", numbering.Suffix) : null,
                    numbering.Format is "a" or "A" ? new XAttribute(Style + "num-letter-sync", "true") : null)
                : new XElement(Text + "list-level-style-bullet", new XAttribute(Text + "bullet-char", paragraph.BulletCharacter)));
            format.SetAttributeValue(Text + "level", "1");
            if (picture is null && paragraph.BulletAppearance is { } marker)
            {
                var color = marker.Color?.Paint is { FromTheme: false, Adjustments.IsDefaultOrEmpty: true } direct
                    ? direct.Value : paragraph.ResolvedBulletColor;
                var family = marker.Font?.Family;
                if (family?.StartsWith('+') == true) family = paragraph.ResolvedBulletFont;
                var properties = new XElement(Style + "text-properties",
                    color is not null ? new XAttribute(Fo + "color", color) : null,
                    family is not null ? new XAttribute(Fo + "font-family", family) : null,
                    marker.Size?.Points is { } points ? new XAttribute(Fo + "font-size", Point(points)) :
                    marker.Size?.Ratio is { } ratio ? new XAttribute(Fo + "font-size", Decimal(ratio * 100) + "%") : null);
                if (properties.HasAttributes) format.Add(properties);
            }
            string key = format.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
            if (_lists.TryGetValue(key, out var existing)) return existing;
            string name = "L" + (_lists.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _lists.Add(key, name);
            _items.Add(new XElement(Text + "list-style", new XAttribute(Style + "name", name), format));
            return name;
        }

        internal XElement Content(params XElement[] definitions) => new(Office + "automatic-styles", definitions, _items);
    }

    private static XElement Root(string name, params object[] content) => new(Office + name,
        new XAttribute(Office + "version", Version), Namespace("office", Office), Namespace("draw", Draw),
        Namespace("style", Style), Namespace("text", Text), Namespace("table", Table), Namespace("presentation", Presentation),
        Namespace("svg", Svg), Namespace("fo", Fo), Namespace("xlink", Link), Namespace("anim", Animation),
        Namespace("smil", Smil), Namespace("script", Script), Namespace("dom", Events), Namespace("number", NumberStyle), content);

    private static XAttribute Namespace(string prefix, XNamespace name) => new(XNamespace.Xmlns + prefix, name.NamespaceName);
    private static XElement Entry(string path, string mediaType) => new(Manifest + "file-entry",
        new XAttribute(Manifest + "full-path", path), new XAttribute(Manifest + "media-type", mediaType));

    private static IEnumerable<XAttribute> Paint(string? fill)
    {
        string? color = Color(fill);
        yield return new(Draw + "fill", color is null ? "none" : "solid");
        if (color is not null) yield return new(Draw + "fill-color", color);
    }

    private static IEnumerable<XAttribute> Stroke(string? stroke, double width)
    {
        string? color = Color(stroke);
        yield return new(Draw + "stroke", color is null ? "none" : "solid");
        if (color is null) yield break;
        yield return new(Svg + "stroke-color", color);
        yield return new(Svg + "stroke-width", Point(width));
    }

    private static IEnumerable<XAttribute> Frame(LogicalBounds bounds, double rotation = 0, bool flipX = false, bool flipY = false)
    {
        yield return new(Svg + "width", Point(bounds.Width));
        yield return new(Svg + "height", Point(bounds.Height));
        if (rotation % 360 == 0 && !flipX && !flipY)
        {
            yield return new(Svg + "x", Point(bounds.X));
            yield return new(Svg + "y", Point(bounds.Y));
            yield break;
        }
        double halfWidth = bounds.Width / 2, halfHeight = bounds.Height / 2;
        string transform = $"translate({Point(-halfWidth)} {Point(-halfHeight)})";
        if (flipX || flipY) transform += $" scale({(flipX ? -1 : 1)} {(flipY ? -1 : 1)})";
        if (rotation % 360 != 0) transform += $" rotate({Decimal(-(rotation % 360) * Math.PI / 180)})";
        transform += $" translate({Point(bounds.X + halfWidth)} {Point(bounds.Y + halfHeight)})";
        yield return new(Draw + "transform", transform);
    }

    private static IEnumerable<XAttribute> Reference(string path) =>
        [new(Link + "href", path), new(Link + "type", "simple"), new(Link + "show", "embed"), new(Link + "actuate", "onLoad")];

    private static XAttribute Inset(string side, double size) => new(Fo + ("padding-" + side), Point(Math.Max(0, size)));
    private static string Anchor(SlideTextAnchor anchor) => anchor switch { SlideTextAnchor.Bottom => "bottom", SlideTextAnchor.Center => "middle", _ => "top" };
    private static string AlignmentValue(ParagraphAlignment alignment) => alignment switch
    {
        ParagraphAlignment.Center => "center", ParagraphAlignment.Right => "end", ParagraphAlignment.Justify => "justify", _ => "start"
    };

    private static string? NavigationAction(SlideActionKind kind) => kind switch
    {
        SlideActionKind.Next => "next-page", SlideActionKind.Previous => "previous-page",
        SlideActionKind.First => "first-page", SlideActionKind.Last => "last-page",
        SlideActionKind.LastViewed => "last-visited-page", SlideActionKind.EndShow => "stop", _ => null
    };
}
