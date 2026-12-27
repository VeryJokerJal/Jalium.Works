using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string PresentationDesignIdentity = "presentation:design";
    private static readonly Guid PresentationDesignMarker = new("64368bdd-f4ef-4cbc-a98f-c383f849a142");

    private sealed partial class PresentationDesignReader
    {
        private readonly PackageReader _package;
        private readonly PresentationImageReader _images;
        private readonly SlideVisualReader _visuals;
        private readonly Dictionary<string, XElement?> _xml = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Guid> _layoutIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SlideThemeDesign> _themeParts = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<SlideMasterDesign> _masters = [];
        private readonly List<SlideLayoutDesign> _layouts = [];

        internal PresentationDesignReader(PackageReader package, string part, XElement main, PresentationImageReader images, SlideVisualReader visuals)
        {
            _package = package;
            _images = images;
            _visuals = visuals;
            if (package.UsesWorksIdentities && package.Identity(PresentationDesignIdentity) != PresentationDesignMarker)
                return;

            var masters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var reference in Items(Child(main, "sldMasterIdLst"), "sldMasterId"))
            {
                if (RelationshipId(reference) is not { } id || package.Related(part, "slideMaster", id) is not { } path ||
                    !masters.Add(path) || _masters.Count == 128)
                {
                    Limited = true;
                    continue;
                }
                ReadMaster(path);
            }
            if (_layouts.Count != 0)
            {
                var themes = _themeParts.Values.Where(theme => _masters.Any(master => master.ThemeId == theme.Id))
                    .DistinctBy(theme => theme.Id).ToImmutableArray();
                var defaults = ReadParagraphStyles(Child(main, "defaultTextStyle"), properties => Paint(properties), out bool limitedDefaults,
                    _images.BulletReader(part));
                Limited |= limitedDefaults;
                Design = new(themes, [.. _masters], [.. _layouts]) { DefaultParagraphs = defaults };
            }
            else if (!package.UsesWorksIdentities)
                Limited = true;
        }

        internal static SlideObjectDesign? BindPicture(XElement? placeholder, XElement? transform)
        {
            if (!TryPlaceholder(placeholder, out uint index, out string type)) return null;
            var inherited = SlideInheritedFormatting.None;
            if (Child(transform, "off") is null || Child(transform, "ext") is null)
            {
                inherited |= SlideInheritedFormatting.Bounds;
                if (Attr(transform, "rot") is null) inherited |= SlideInheritedFormatting.Rotation;
            }
            return new(index, type, inherited);
        }

        internal PresentationDesign? Design { get; }
        internal bool Limited { get; private set; }
        internal ImmutableDictionary<Guid, string> SourceLayouts =>
            _layoutIds.ToImmutableDictionary(item => item.Value, item => item.Key);

        internal XElement? Part(string? part)
        {
            if (part is null) return null;
            if (!_xml.TryGetValue(part, out var xml))
                _xml.Add(part, xml = _package.TryXml(part));
            return xml;
        }

        internal SlideDesignBinding? Bind(string? layout, XElement slide)
        {
            if (layout is null || !_layoutIds.TryGetValue(layout, out var id))
            {
                if (Design is not null) Limited = true;
                return null;
            }
            var mapping = Child(slide, "clrMapOvr");
            return new(id, Background(Child(slide, "cSld")), ReadMap(Child(mapping, "overrideClrMapping")),
                Child(mapping, "masterClrMapping") is not null, MasterArtworkVisible(slide));
        }

        internal SlideObjectDesign? BindShape(XElement shape, XElement? placeholder, XElement? geometry, XElement? text, XElement? font,
            Func<XElement, SlidePictureBullet?>? readBullet = null)
        {
            var shapeProperties = Child(shape, "spPr");
            var style = Child(shape, "style");
            var color = Paint(font);
            var fill = Paint(shapeProperties);
            var line = Paint(Child(shapeProperties, "ln"));
            bool inPlaceholder = TryPlaceholder(placeholder, out uint index, out string type);
            if (!inPlaceholder)
            {
                color ??= Paint(Child(style, "fontRef"), direct: true);
                fill ??= StylePaint("fillRef");
                line ??= StylePaint("lnRef");
            }
            string? latin = Typeface(Child(font, "latin")), eastAsian = Typeface(Child(font, "ea"));
            if (inPlaceholder)
            {
                var formatting = SlideInheritedFormatting.None;
                if (Child(geometry, "off") is null || Child(geometry, "ext") is null) formatting |= SlideInheritedFormatting.Bounds;
                if (Attr(geometry, "rot") is null && (formatting & SlideInheritedFormatting.Bounds) != 0) formatting |= SlideInheritedFormatting.Rotation;
                if (Attr(font, "sz") is null) formatting |= SlideInheritedFormatting.PointSize;
                if (Attr(font, "b") is null) formatting |= SlideInheritedFormatting.Bold;
                if (Attr(text, "algn") is null) formatting |= SlideInheritedFormatting.Alignment;
                if (color is null) formatting |= SlideInheritedFormatting.TextColor;
                if (fill is null) formatting |= SlideInheritedFormatting.Fill;
                if (line is null) formatting |= SlideInheritedFormatting.Line;
                if (latin is null) formatting |= SlideInheritedFormatting.LatinFont;
                if (eastAsian is null) formatting |= SlideInheritedFormatting.EastAsianFont;
                var body = Child(shape, "txBody");
                var textBody = body is null ? null : ReadTextBodyFormatting(Child(body, "bodyPr"), out _);
                var styles = ReadParagraphStyles(Child(body, "lstStyle"), properties => Paint(properties), out bool limitedStyles, readBullet);
                Limited |= limitedStyles;
                if (body is not null)
                {
                    // Character sources belong to the paragraph hierarchy and individual runs.
                    formatting |= SlideInheritedFormatting.PointSize | SlideInheritedFormatting.Bold | SlideInheritedFormatting.TextColor |
                        SlideInheritedFormatting.LatinFont | SlideInheritedFormatting.EastAsianFont;
                    color = null;
                    latin = eastAsian = null;
                }
                return new(index, type, formatting, color, fill, line, latin, eastAsian) { TextBody = textBody, Paragraphs = styles };
            }
            bool linked = color is { FromTheme: true } || fill is { FromTheme: true } || line is { FromTheme: true } ||
                HasAdjustments(color) || HasAdjustments(fill) || HasAdjustments(line) ||
                latin?.StartsWith('+') == true || eastAsian?.StartsWith('+') == true;
            return linked ? new(TextColor: color, Fill: fill, Line: line, LatinFont: latin, EastAsianFont: eastAsian) : null;

            SlidePaint? StylePaint(string name)
            {
                var source = Child(style, name);
                if (source is null) return null;
                if (Attr(source, "idx") is null or "0") return SlidePaint.None;
                Limited = true; // The matrix can contain gradients, line effects or transforms.
                return Paint(source, direct: true);
            }

            static bool HasAdjustments(SlidePaint? paint) => paint is not null && !paint.Adjustments.IsDefaultOrEmpty;
        }

        private void ReadMaster(string path)
        {
            if (Part(path) is not { } master || master.Name.LocalName != "sldMaster" ||
                _package.Related(path, "theme") is not { } themePath || ReadTheme(themePath) is not { } theme)
            {
                Limited = true;
                return;
            }
            Guid masterId = _package.Identity(DesignKey("master", path));
            int start = _layouts.Count;
            foreach (var reference in Items(Child(master, "sldLayoutIdLst"), "sldLayoutId"))
            {
                if (RelationshipId(reference) is not { } child || _package.Related(path, "slideLayout", child) is not { } layoutPath ||
                    _layoutIds.ContainsKey(layoutPath) || _layouts.Count == 2048 ||
                    Part(layoutPath) is not { } layout || layout.Name.LocalName != "sldLayout" ||
                    !string.Equals(_package.Related(layoutPath, "slideMaster"), path, StringComparison.OrdinalIgnoreCase))
                {
                    Limited = true;
                    continue;
                }
                var content = Child(layout, "cSld");
                string type = Attr(layout, "type") ?? "cust";
                if (!SlideDesignProjection.LayoutTypes.Contains(type))
                {
                    Limited = true;
                    type = "cust";
                }
                Guid id = _package.Identity(DesignKey("layout", layoutPath));
                _layoutIds.Add(layoutPath, id);
                _layouts.Add(new(id, Name(Attr(content, "name") ?? Attr(layout, "matchingName"), $"版式 {_layouts.Count + 1}"),
                    masterId, Placeholders(content, _images.BulletReader(layoutPath)), Background(content),
                    ReadMap(Child(Child(layout, "clrMapOvr"), "overrideClrMapping")), type)
                {
                    Artwork = Artwork(content, layoutPath, allowGroups: true),
                    ShowMasterArtwork = MasterArtworkVisible(layout)
                });
                Limited |= layout.Elements().Any(el => el.Name.LocalName is not ("cSld" or "clrMapOvr"));
            }
            if (_layouts.Count == start)
            {
                Limited = true;
                return;
            }
            var masterContent = Child(master, "cSld");
            var styles = Child(master, "txStyles");
            var readBullet = _images.BulletReader(path);
            _masters.Add(new(masterId, Name(Attr(masterContent, "name"), $"母版 {_masters.Count + 1}"), theme.Id,
                Placeholders(masterContent, readBullet), Background(masterContent), ReadMap(Child(master, "clrMap")))
            {
                TitleStyle = TextDefaults(Child(styles, "titleStyle"), readBullet),
                BodyStyle = TextDefaults(Child(styles, "bodyStyle"), readBullet),
                OtherStyle = TextDefaults(Child(styles, "otherStyle"), readBullet),
                Artwork = Artwork(masterContent, path, allowGroups: true)
            });
            Limited |= master.Elements().Any(el => el.Name.LocalName is not ("cSld" or "clrMap" or "sldLayoutIdLst" or "txStyles"));
        }

        private SlideThemeDesign? ReadTheme(string path)
        {
            if (_themeParts.TryGetValue(path, out var existing)) return existing;
            if (_themeParts.Count == 128 || Part(path) is not { } root || root.Name.LocalName != "theme" ||
                Child(Child(root, "themeElements"), "clrScheme") is not { } colors) return null;
            var palette = ReadPalette(colors);
            var fonts = Child(Child(root, "themeElements"), "fontScheme");
            var major = Child(fonts, "majorFont");
            var minor = Child(fonts, "minorFont");
            string? EastAsian(XElement? parent) => Typeface(Child(parent, "ea")) ??
                Typeface(Items(parent, "font").FirstOrDefault(item => Attr(item, "script") == "Hans"));
            string themeName = Name(Attr(root, "name") ?? Attr(colors, "name"), $"主题 {_themeParts.Count + 1}");
            string schemeName = Name(Attr(colors, "name"), themeName);
            var theme = new SlideThemeDesign(_package.Identity(DesignKey("theme", path)), themeName, palette,
                Typeface(Child(major, "latin")), Typeface(Child(minor, "latin")), EastAsian(major), EastAsian(minor))
            {
                ColorSchemeName = schemeName == themeName ? null : schemeName,
                ColorSchemes = ReadExtraSchemes(Child(root, "extraClrSchemeLst"))
            };
            if (_themeParts.Values.FirstOrDefault(item => item.Id == theme.Id) is { } first)
            {
                bool same = first with { Colors = theme.Colors, ColorSchemes = theme.ColorSchemes } == theme &&
                    SlideThemeColorScheme.SameValues(first.Colors, theme.Colors) &&
                    first.ColorSchemes.Length == theme.ColorSchemes.Length &&
                    first.ColorSchemes.Zip(theme.ColorSchemes).All(entry => entry.First.SameAs(entry.Second));
                theme = same ? first : theme with { Id = _package.Identity(DesignKey("theme-variant", path)) };
            }
            _themeParts.Add(path, theme);
            Limited |= root.Elements().Any(el => el.Name.LocalName is not ("themeElements" or "objectDefaults" or "extraClrSchemeLst"));
            return theme;
        }

        private ImmutableArray<SlideThemeColorScheme> ReadExtraSchemes(XElement? list)
        {
            var schemes = ImmutableArray.CreateBuilder<SlideThemeColorScheme>();
            foreach (var source in list?.Elements() ?? [])
            {
                if (schemes.Count == SlideThemeColorScheme.MaximumCount)
                {
                    Limited = true;
                    break;
                }
                if (source.Name != A + "extraClrScheme" || source.Element(A + "clrScheme") is not { } colors)
                {
                    Limited = true;
                    continue;
                }
                schemes.Add(new(Name(Attr(colors, "name"), $"配色方案 {schemes.Count + 1}"), ReadPalette(colors),
                    ReadMap(source.Element(A + "clrMap"))));
            }
            return schemes.ToImmutable();
        }

        private ImmutableDictionary<string, string> ReadPalette(XElement colors)
        {
            var palette = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (string slot in SlideDesignProjection.ColorSlots)
            {
                var color = Child(colors, slot);
                var system = Child(color, "sysClr");
                string? rgb = HexColor(Attr(Child(color, "srgbClr"), "val") ?? Attr(system, "lastClr")) ??
                    (Attr(system, "val") switch { "window" => "#FFFFFF", "windowText" => "#000000", _ => null });
                if (rgb is null)
                {
                    Limited = true;
                    rgb = slot.StartsWith("lt", StringComparison.Ordinal) ? "#FFFFFF" : "#172A24";
                }
                palette.Add(slot, rgb);
            }
            return palette.ToImmutable();
        }

        private ImmutableArray<SlidePlaceholderDefinition> Placeholders(XElement? content, Func<XElement, SlidePictureBullet?> readBullet)
        {
            var result = ImmutableArray.CreateBuilder<SlidePlaceholderDefinition>();
            var used = new HashSet<uint>();
            foreach (var shape in Child(content, "spTree")?.Elements() ?? [])
            {
                if (SlideShapePlaceholder(shape) is not { } placeholder) continue;
                if (!TryPlaceholder(placeholder, out uint index, out string type) || index == uint.MaxValue || !used.Add(index) || result.Count == 512)
                {
                    Limited = true;
                    continue;
                }
                var properties = Child(shape, "spPr");
                var body = Child(shape, "txBody");
                var prompt = Child(Items(body, "p").FirstOrDefault(), "pPr");
                var font = ParagraphLevel(prompt) == 0 ? Child(prompt, "defRPr") : null;
                var transform = Child(properties, "xfrm");
                LogicalBounds? bounds = ReadBounds(transform);
                var bodyFormat = ReadTextBodyFormatting(Child(body, "bodyPr"), out bool limitedBody);
                var paragraphStyles = ReadParagraphStyles(Child(body, "lstStyle"), properties => Paint(properties),
                    out bool limitedStyles, readBullet);
                if (ReadParagraphFormatting(prompt, out bool limitedPrompt, properties => Paint(properties), readPicture: readBullet) is { } local)
                {
                    int level = ParagraphLevel(prompt);
                    // Keep the template prompt's common font fields writable through the existing SDK properties.
                    if (level == 0 && local.Characters is { } characters)
                    {
                        var emphasis = new SlideCharacterFormatting(Italic: characters.Italic, Underline: characters.Underline);
                        local = local with { Characters = emphasis == SlideCharacterFormatting.Empty ? null : emphasis };
                    }
                    if (local != SlideParagraphFormatting.Empty)
                    {
                        paragraphStyles ??= ImmutableDictionary<int, SlideParagraphFormatting>.Empty;
                        paragraphStyles = paragraphStyles.SetItem(level, local.Over(paragraphStyles.GetValueOrDefault(level)));
                    }
                }
                Limited |= limitedBody || limitedStyles || limitedPrompt;
                result.Add(new(index, type, ReadTextFormatting(prompt, font) with
                {
                    Bounds = bounds,
                    TextBody = bodyFormat == SlideTextBodyFormatting.Empty ? null : bodyFormat,
                    Paragraphs = paragraphStyles,
                    Rotation = Attr(transform, "rot") is { } rotation ? Number(rotation) / 60_000 : bounds is not null ? 0 : null,
                    Fill = Paint(properties),
                    Line = Paint(Child(properties, "ln"))
                }));
                Limited |= shape.Name.LocalName == "pic" || Attr(transform, "flipH") is "1" or "true" || Attr(transform, "flipV") is "1" or "true" ||
                    properties?.Elements().Any(item => item.Name.LocalName is not ("xfrm" or "prstGeom" or "solidFill" or "noFill" or "ln")) == true ||
                    Child(shape, "style") is not null;
            }
            return result.ToImmutable();
        }

        private ImmutableArray<SlideObject> Artwork(XElement? content, string part, bool allowGroups = false)
        {
            int visited = 0;
            return ReadLayer(Child(content, "spTree"), null, 0);

            ImmutableArray<SlideObject> ReadLayer(XElement? tree, string? parentKey, int depth)
            {
                var objects = ImmutableArray.CreateBuilder<SlideObject>();
                foreach (var native in tree?.Elements() ?? [])
                {
                    if (native.Name.LocalName is "nvGrpSpPr" or "grpSpPr" || SlideShapePlaceholder(native) is not null) continue;
                    if (++visited > SlideDesignProjection.MaximumArtworkObjects)
                    {
                        Limited = true;
                        break;
                    }
                    _package.CheckCancellation();
                    var key = ArtworkKey(part, objects.Count, parentKey);
                    var item = native.Name.LocalName == "grpSp"
                        ? ReadArtworkGroup(native, key, depth, objects.Count) : ReadArtworkShape(native, part, key);
                    if (item is not null) objects.Add(item);
                }
                return objects.ToImmutable();
            }

            SlideObject? ReadArtworkGroup(XElement native, string key, int depth, int index)
            {
                if (!allowGroups || depth == SlideObjectTree.MaximumDepth)
                {
                    Limited = true;
                    return null;
                }
                var children = ReadLayer(native, key, depth + 1);
                if (children.IsEmpty) { Limited = true; return null; }
                var properties = Child(native, "grpSpPr");
                var transform = Child(properties, "xfrm");
                var item = ReadGroup(native, transform, children, _package.Identity(key), index);
                if (!SlideObjectTree.ValidFrame(item.Bounds) || !SlideObjectTree.ValidFrame(item.Group!.ChildBounds))
                {
                    Limited = true;
                    return null;
                }
                Limited |= properties?.Elements().Any(element => element.Name.LocalName != "xfrm") == true ||
                    Child(native, "extLst") is not null;
                return ArtworkShape(native, transform, item);
            }
        }

        private SlideObject? ReadArtworkShape(XElement native, string part, string key)
        {
            var properties = Child(native, "spPr");
            var transform = Child(properties, "xfrm");
            if (ReadBounds(transform, 1d / EmuPerPoint) is not { } bounds)
            {
                Limited = true;
                return null;
            }
            if (native.Name.LocalName == "pic") return ReadArtworkPicture(native, part, key, bounds, transform);
            string? geometry = Attr(Child(properties, "prstGeom"), "prst");
            if (native.Name.LocalName is not ("sp" or "cxnSp") || geometry is not ("rect" or "ellipse" or "line"))
            {
                Limited = true;
                return null;
            }
            var body = Child(native, "txBody");
            var paragraph = Child(Items(body, "p").FirstOrDefault(), "pPr") ?? SlideTextDefaultParagraph(body);
            var font = Child(paragraph, "defRPr") ?? ChildrenDeep(body, "rPr").FirstOrDefault();
            string text = string.Join('\n', Items(body, "p").Select(PrintParagraph));
            if (text.Length > 8192)
            {
                Limited = true;
                return null;
            }
            var style = BindShape(native, null, transform, paragraph, font);
            var color = Paint(font);
            var fill = Paint(properties);
            var line = Paint(Child(properties, "ln"));
            var kind = geometry switch
            {
                "ellipse" => SlideObjectKind.Ellipse,
                "line" => SlideObjectKind.Line,
                _ when Attr(Child(Child(native, "nvSpPr"), "cNvSpPr"), "txBox") is "1" or "true" => SlideObjectKind.Text,
                _ => SlideObjectKind.Rectangle
            };
            var item = new SlideObject(_package.Identity(key), kind, bounds, text,
                Math.Clamp(Number(Attr(font, "sz"), 2400) / 100, 1, 400),
                color is { FromTheme: false, Value: { } rgb } ? rgb : "#172A24",
                fill is { FromTheme: false } ? fill.Value : null, Attr(font, "b") is "1" or "true",
                line is { FromTheme: false } ? line.Value : null, Number(Attr(transform, "rot")) / 60_000,
                ReadSlideTextAlignment(Attr(paragraph, "algn")) ?? ParagraphAlignment.Left)
            {
                Design = style,
                TextBox = ReadSlideTextBox(body, null, font, null, kind, null, out bool limitedBox)
            };
            Limited |= limitedBox || body is not null && HasRichSlideText(body) ||
                properties?.Elements().Any(el => el.Name.LocalName is not ("xfrm" or "prstGeom" or "solidFill" or "noFill" or "ln")) == true;
            return ArtworkShape(native, transform, item) with { IsDecorative = true };
        }

        private SlideObject? ReadArtworkPicture(XElement native, string part, string key, LogicalBounds bounds, XElement? transform)
        {
            var fill = Child(native, "blipFill");
            var blip = Child(fill, "blip");
            var imageId = EmbedId(blip);
            var imagePart = imageId is null ? null : _package.Related(part, "image", imageId);
            var vector = _visuals.Svg(blip, part);
            var raster = imagePart?.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) == true && vector is not null
                ? null : _images.Read(imagePart, part, required: vector is null || imageId is not null);
            if (raster is null && vector is null)
            {
                Limited = true;
                return null;
            }
            var crop = PictureCrop(fill);
            var shapeProperties = Child(native, "spPr");
            var mask = ReadPictureMask(shapeProperties, out var maskAdjustments, out var outline, out bool limitedMask);
            var opacity = ReadPictureOpacity(blip, out bool limitedEffects);
            var original = _images.ReadOriginal(blip, part, vector is null ? raster : null);
            Limited |= crop is { IsValid: false } || Child(fill, "tile") is not null || limitedEffects ||
                blip?.Attribute(R + "link") is not null || limitedMask ||
                shapeProperties?.Elements().Any(item => item.Name.LocalName is not ("xfrm" or "prstGeom" or "custGeom")) == true;
            var picture = new SlideObject(_package.Identity(key), SlideObjectKind.Image, bounds,
                Rotation: Number(Attr(transform, "rot")) / 60_000, AssetId: raster?.Id, Crop: crop is { IsValid: true } ? crop : null)
            { Visual = vector, PictureMask = mask, PictureMaskAdjustments = maskAdjustments, PictureOutline = outline,
                PictureOpacity = opacity, OriginalPictureAssetId = original };
            return ArtworkShape(native, transform, picture);
        }

        private SlideObject ArtworkShape(XElement native, XElement? transform, SlideObject item)
        {
            var descriptor = SlideNonVisualProperties(native);
            Limited |= Child(descriptor, "hlinkClick") is not null || Child(descriptor, "hlinkHover") is not null;
            var effects = SlideShapeEffects.Read(Child(native, item.Group is null ? "spPr" : "grpSpPr"));
            Limited |= effects is { Present: not SlideEffectKind.None };
            return ReadShapeAccessibility(descriptor, item with
            {
                Effects = effects,
                FlipHorizontal = Attr(transform, "flipH") is "1" or "true",
                FlipVertical = Attr(transform, "flipV") is "1" or "true"
            });
        }

        private static LogicalBounds? ReadBounds(XElement? transform, double minimum = 1)
        {
            var position = Child(transform, "off");
            var size = Child(transform, "ext");
            return position is null || size is null ? null :
                new(Number(Attr(position, "x")) / EmuPerPoint, Number(Attr(position, "y")) / EmuPerPoint,
                    Math.Clamp(Number(Attr(size, "cx")) / EmuPerPoint, minimum, 14_400),
                    Math.Clamp(Number(Attr(size, "cy")) / EmuPerPoint, minimum, 14_400));
        }

        private SlidePlaceholderFormatting? TextDefaults(XElement? style, Func<XElement, SlidePictureBullet?> readBullet)
        {
            var formatting = new SlidePlaceholderFormatting
            {
                Paragraphs = ReadParagraphStyles(style, properties => Paint(properties), out bool limited, readBullet)
            };
            Limited |= limited;
            return formatting == SlidePlaceholderFormatting.Empty ? null : formatting;
        }

        private SlidePlaceholderFormatting ReadTextFormatting(XElement? paragraph, XElement? font)
        {
            Limited |= font?.Elements().Any(el => el.Name.LocalName is not ("solidFill" or "noFill" or "latin" or "ea" or "cs" or "sym")) == true;
            return new(PointSize: Attr(font, "sz") is { } size ? Math.Clamp(Number(size, 2400) / 100, 1, 400) : null,
                Bold: Attr(font, "b") is { } bold ? bold is "1" or "true" : null, Alignment: ReadSlideTextAlignment(Attr(paragraph, "algn")),
                TextColor: Paint(font), LatinFont: Typeface(Child(font, "latin")), EastAsianFont: Typeface(Child(font, "ea")));
        }

        private SlidePaint? Background(XElement? content)
        {
            var background = Child(content, "bg");
            if (background is null) return null;
            if (Child(background, "bgRef") is { } reference)
            {
                Limited |= Attr(reference, "idx") != "1001";
                return Paint(reference, direct: true);
            }
            return Paint(Child(background, "bgPr"));
        }

        internal SlidePaint? Paint(XElement? container, bool direct = false)
        {
            if (container is null) return null;
            if (!direct && Child(container, "noFill") is not null) return SlidePaint.None;
            var fill = direct ? container : Child(container, "solidFill");
            if (fill is null)
            {
                Limited |= container.Elements().Any(item => item.Name.LocalName is "gradFill" or "pattFill" or "blipFill" or "grpFill");
                return null;
            }
            var color = fill.Elements().FirstOrDefault();
            string? value = color?.Name.LocalName switch
            {
                "srgbClr" => HexColor(Attr(color, "val")),
                "sysClr" => HexColor(Attr(color, "lastClr")),
                "schemeClr" => Attr(color, "val"),
                _ => null
            };
            var paint = new SlidePaint(value, color?.Name.LocalName == "schemeClr");
            if (value is null || !SlideDesignProjection.ValidPaint(paint))
            {
                if (color is not null) Limited = true;
                return null;
            }
            var transforms = ImmutableArray.CreateBuilder<SlideColorAdjustment>();
            foreach (var element in color?.Elements() ?? [])
            {
                SlideColorAdjustmentKind? kind = element.Name.LocalName switch
                {
                    "tint" => SlideColorAdjustmentKind.Tint,
                    "shade" => SlideColorAdjustmentKind.Shade,
                    "lumMod" => SlideColorAdjustmentKind.LuminanceMultiplier,
                    "lumOff" => SlideColorAdjustmentKind.LuminanceOffset,
                    _ => null
                };
                if (kind is { } adjustment && transforms.Count < 16 &&
                    int.TryParse(Attr(element, "val"), NumberStyles.None, CultureInfo.InvariantCulture, out int amount) && amount is >= 0 and <= 100_000)
                    transforms.Add(new(adjustment, amount));
                else if (element.Name.LocalName != "alpha" || Attr(element, "val") != "100000")
                    Limited = true;
            }
            return transforms.Count == 0 ? paint : paint with { Adjustments = transforms.ToImmutable() };
        }

        private ImmutableDictionary<string, string>? ReadMap(XElement? source)
        {
            if (source is null) return null;
            var map = SlideDesignProjection.DefaultColorMap.ToBuilder();
            foreach (var attribute in source.Attributes())
            {
                string key = attribute.Name.LocalName;
                if (map.ContainsKey(key) && SlideDesignProjection.ColorSlots.Contains(attribute.Value))
                    map[key] = attribute.Value;
                else if (!attribute.IsNamespaceDeclaration) Limited = true;
            }
            return map.ToImmutable();
        }

        private static string? Typeface(XElement? element) =>
            Attr(element, "typeface") is { Length: > 0 and <= 127 } text && !text.Any(char.IsControl) &&
            (text[0] != '+' || text is "+mj-lt" or "+mn-lt" or "+mj-ea" or "+mn-ea") ? text : null;

        private static string Name(string? value, string fallback)
            => !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl) ? value : fallback;

        private static bool TryPlaceholder(XElement? element, out uint index, out string type)
        {
            type = Attr(element, "type") ?? "obj";
            if (!uint.TryParse(Attr(element, "idx"), NumberStyles.None, CultureInfo.InvariantCulture, out index))
                index = 0;
            return element is not null && SlideDesignProjection.PlaceholderTypes.Contains(type);
        }
    }

    private static XElement? SlideShapePlaceholder(XElement shape) =>
        Child(Child(Child(shape, "nvSpPr") ?? Child(shape, "nvPicPr"), "nvPr"), "ph");
    private static string DesignKey(string kind, string part) => $"presentation:{kind}:{part.ToLowerInvariant()}";
    private static string ArtworkKey(string part, int index, string? parent = null) => $"{parent ?? DesignKey("artwork", part)}:{index}";
    private static bool MasterArtworkVisible(XElement element) => Attr(element, "showMasterSp") is not ("0" or "false");
}
