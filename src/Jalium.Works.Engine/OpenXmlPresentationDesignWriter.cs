using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class PresentationDesignWriter
    {
        private readonly PackageWriter _package;
        private readonly PresentationDesign _design;
        private readonly ImmutableDictionary<Guid, RasterAsset> _assets;
        private readonly SlideVisualWriter _visuals;
        private readonly Dictionary<Guid, int> _layoutNumbers;
        private readonly Dictionary<Guid, int> _masterNumbers;
        private readonly Dictionary<Guid, SlideThemeDesign> _themes;

        internal PresentationDesignWriter(PackageWriter package, PresentationDesign design, ImmutableDictionary<Guid, RasterAsset> assets,
            SlideVisualWriter visuals)
        {
            _package = package;
            _design = design;
            _assets = assets;
            _visuals = visuals;
            _themes = design.Themes.ToDictionary(theme => theme.Id);
            _layoutNumbers = design.Layouts.Select((layout, index) => (layout.Id, Number: index + 1)).ToDictionary(item => item.Id, item => item.Number);
            _masterNumbers = design.Masters.Select((master, index) => (master.Id, Number: index + 1)).ToDictionary(item => item.Id, item => item.Number);
        }

        internal string NotesThemeFile => $"theme{_design.Masters.Length + 1}.xml";

        internal string LayoutTarget(Slide slide) => $"../slideLayouts/slideLayout{(slide.Design is { } design ? _layoutNumbers[design.LayoutId] : 1)}.xml";

        internal XElement WriteMasterList(List<(string Id, string Type, string Target)> presentationRelationships)
        {
            _package.Identity(PresentationDesignIdentity, PresentationDesignMarker);
            var masterList = new XElement(P + "sldMasterIdLst");
            foreach (var master in _design.Masters)
            {
                int masterNumber = _masterNumbers[master.Id];
                // PowerPoint expects each slide master to own a separate theme part.
                string themeTarget = $"theme/theme{masterNumber}.xml";
                string themePart = "ppt/" + themeTarget;
                var theme = _themes[master.ThemeId];
                _package.Identity(DesignKey("theme", themePart), theme.Id);
                _package.Add(themePart, WritePresentationTheme(theme), ThemeMime);
                string relationshipId = $"rIdMaster{masterNumber}";
                string masterTarget = $"slideMasters/slideMaster{masterNumber}.xml";
                string masterPart = "ppt/" + masterTarget;
                presentationRelationships.Add((relationshipId, "slideMaster", masterTarget));
                masterList.Add(new XElement(P + "sldMasterId", new XAttribute("id", 2_147_483_647L + masterNumber), new XAttribute(R + "id", relationshipId)));
                _package.Identity(DesignKey("master", masterPart), master.Id);
                var layoutList = new XElement(P + "sldLayoutIdLst");
                var masterRelationships = new List<(string Id, string Type, string Target)>
                {
                    ("rIdTheme", "theme", "../" + themeTarget)
                };
                var masterBullets = new PresentationBulletWriter(_package, _assets, masterRelationships);
                foreach (var layout in _design.Layouts.Where(item => item.MasterId == master.Id))
                {
                    int layoutNumber = _layoutNumbers[layout.Id];
                    string layoutRelationship = $"rIdLayout{layoutNumber}";
                    string layoutTarget = $"slideLayouts/slideLayout{layoutNumber}.xml";
                    string layoutPart = "ppt/" + layoutTarget;
                    masterRelationships.Add((layoutRelationship, "slideLayout", "../" + layoutTarget));
                    layoutList.Add(new XElement(P + "sldLayoutId", new XAttribute("id", 2_147_500_000L + layoutNumber),
                        new XAttribute(R + "id", layoutRelationship)));
                    _package.Identity(DesignKey("layout", layoutPart), layout.Id);
                    var layoutRelationships = new List<(string Id, string Type, string Target)>
                    {
                        ("rIdMaster", "slideMaster", "../" + masterTarget)
                    };
                    var layoutBullets = new PresentationBulletWriter(_package, _assets, layoutRelationships);
                    _package.Add(layoutPart, new XElement(P + "sldLayout", DeckNamespaces(), new XAttribute("type", layout.Type),
                        new XAttribute("preserve", 1), layout.ShowMasterArtwork ? null : new XAttribute("showMasterSp", 0),
                        DesignCommonSlide(TemplateShapes(layoutPart, layout.Placeholders, layout.Artwork, layoutRelationships, layoutBullets),
                            layout.Background, layout.Name),
                        DesignColorMapOverride(layout.ColorMap, useMaster: true)), DeckMime + "slideLayout+xml");
                    _package.Relationships(layoutPart, layoutRelationships.ToArray());
                }
                _package.Add(masterPart, new XElement(P + "sldMaster", DeckNamespaces(),
                    DesignCommonSlide(TemplateShapes(masterPart, master.Placeholders, master.Artwork, masterRelationships, masterBullets),
                        master.Background, master.Name),
                    new XElement(P + "clrMap", ColorMapAttributes(master.ColorMap)), layoutList,
                    new XElement(P + "txStyles", MasterTextStyle("titleStyle", master.TitleStyle, masterBullets, _design.DefaultParagraphs),
                        MasterTextStyle("bodyStyle", master.BodyStyle, masterBullets, _design.DefaultParagraphs),
                        MasterTextStyle("otherStyle", master.OtherStyle, masterBullets, _design.DefaultParagraphs))), DeckMime + "slideMaster+xml");
                _package.Relationships(masterPart, masterRelationships.ToArray());
            }
            return masterList;
        }

        private IEnumerable<XElement> TemplateShapes(string part, ImmutableArray<SlidePlaceholderDefinition> placeholders,
            ImmutableArray<SlideObject> artwork, List<(string Id, string Type, string Target)> relationships, PresentationBulletWriter pictures)
        {
            int nextId = 2;
            foreach (var item in WriteLayer(artwork, null)) yield return item;
            foreach (var placeholder in placeholders)
                yield return WriteTemplatePlaceholder(placeholder, nextId++, pictures);

            IEnumerable<XElement> WriteLayer(ImmutableArray<SlideObject> items, string? parentKey)
            {
                for (int index = 0; index < items.Length; index++)
                {
                    var item = items[index];
                    string key = ArtworkKey(part, index, parentKey);
                    _package.Identity(key, item.Id);
                    int id = nextId++;
                    yield return item.Group is { } group
                        ? WriteShapeAccessibility(WriteGroup(item, group, id, null, WriteLayer(group.Children, key)), item)
                        : item.Visual is { } visual ? _visuals.Write(item, visual, id, null, relationships)
                        : item.AssetId is not null ? WriteRasterPicture(_package, item, _assets, id, null, relationships)
                        : WriteShapeAccessibility(WriteSlideObject(item, id, pictures: pictures), item);
                }
            }
        }
    }

    private static XElement WriteTemplatePlaceholder(SlidePlaceholderDefinition definition, int id, PresentationBulletWriter? pictures = null)
    {
        var style = definition.Formatting;
        return new(P + "sp", new XElement(P + "nvSpPr",
                new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"{definition.Type} {definition.Index}")),
                new XElement(P + "cNvSpPr", new XElement(A + "spLocks", new XAttribute("noGrp", 1))),
                new XElement(P + "nvPr", WritePlaceholder(definition.Index, definition.Type))),
            new XElement(P + "spPr", DesignTransform(style.Bounds, style.Rotation),
                DesignFill(style.Fill), style.Line is { } line ? new XElement(A + "ln", DesignFill(line)) : null),
            new XElement(P + "txBody", WriteTextBodyFormatting(style.TextBody),
                new XElement(A + "lstStyle", WriteParagraphStyles(style.Paragraphs, pictures: pictures)),
                new XElement(A + "p", DesignParagraph("pPr", style))));
    }

    private static XElement MasterTextStyle(string name, SlidePlaceholderFormatting? style, PresentationBulletWriter pictures,
        ImmutableDictionary<int, SlideParagraphFormatting>? defaults)
    {
        var styles = style?.Paragraphs;
        for (int level = 0; defaults is not null && level <= 8; level++)
        {
            var inherited = SlideParagraphFormatting.AtLevel(defaults, level);
            if (inherited?.Bullet is not { Kind: SlideBulletKind.Picture } image) continue;
            var effective = SlideParagraphFormatting.AtLevel(style?.Paragraphs, level);
            if (effective?.Bullet is not null) continue;
            styles ??= ImmutableDictionary<int, SlideParagraphFormatting>.Empty;
            var local = styles.GetValueOrDefault(level) ?? SlideParagraphFormatting.Empty;
            var appearance = effective?.BulletAppearance?.Over(inherited.BulletAppearance) ?? inherited.BulletAppearance;
            styles = styles.SetItem(level, local with { Bullet = image, BulletAppearance = appearance });
        }
        return new(P + name, WriteParagraphStyles(styles, baseline: style is null ? null :
            new(Alignment: style.Alignment) { Characters = SlideCharacterFormatting.FromPlaceholder(style) }, pictures: pictures));
    }

    private static XElement DesignParagraph(string name, SlidePlaceholderFormatting style)
        => new(A + name, style.Alignment is { } alignment ? new XAttribute("algn", SlideAlignment(alignment)) : null,
            DesignRunProperties("defRPr", style));

    private static XElement DesignRunProperties(string name, SlidePlaceholderFormatting style) => new(A + name,
        style.PointSize is { } points ? new XAttribute("sz", (int)Math.Round(points * 100)) : null,
        style.Bold is { } bold ? new XAttribute("b", bold ? 1 : 0) : null, DesignFill(style.TextColor),
        WriteSlideFont("latin", style.LatinFont), WriteSlideFont("ea", style.EastAsianFont));

    private static XElement? WriteObjectRunProperties(string name, SlideObject item)
        => WriteCharacterFormatting(name, SlideCharacterFormatting.FromObject(item));

    private static bool Writes(SlideObject item, SlideInheritedFormatting attribute) =>
        item.Design is not { } design || (design.Inherited & attribute) == 0;

    private static XElement? DesignFill(SlidePaint? paint)
    {
        if (paint is null) return null;
        if (paint.Value is not { } color) return new(A + "noFill");
        return new(A + "solidFill", new XElement(A + (paint.FromTheme ? "schemeClr" : "srgbClr"),
            new XAttribute("val", paint.FromTheme ? color : ColorValue(color)),
            paint.Adjustments.IsDefaultOrEmpty ? null : paint.Adjustments.Select(adjustment => new XElement(A + (adjustment.Kind switch
            {
                SlideColorAdjustmentKind.Tint => "tint", SlideColorAdjustmentKind.Shade => "shade",
                SlideColorAdjustmentKind.LuminanceMultiplier => "lumMod", _ => "lumOff"
            }), new XAttribute("val", adjustment.Amount)))));
    }

    private static XElement? DesignTransform(LogicalBounds? bounds, double? rotation, bool flipHorizontal = false, bool flipVertical = false)
        => bounds is null && rotation is null && !flipHorizontal && !flipVertical ? null : new(A + "xfrm",
            rotation is { } angle ? new XAttribute("rot", (int)Math.Round(angle % 360 * 60_000)) : null,
            flipHorizontal ? new XAttribute("flipH", 1) : null, flipVertical ? new XAttribute("flipV", 1) : null,
            bounds is null ? null : XY("off", bounds.X, bounds.Y), bounds is null ? null : Ext("ext", bounds.Width, bounds.Height));

    private static XElement WritePlaceholder(uint index, string type) => new(P + "ph",
        type == "obj" ? null : new XAttribute("type", type),
        index == 0 ? null : new XAttribute("idx", index));

    private static XElement? DesignColorMapOverride(ImmutableDictionary<string, string>? map, bool useMaster) =>
        map is not null ? new(P + "clrMapOvr", new XElement(A + "overrideClrMapping", ColorMapAttributes(map))) :
        useMaster ? ColorMapOverride() : null;

    private static IEnumerable<XAttribute> ColorMapAttributes(ImmutableDictionary<string, string>? map)
        => new[] { "bg1", "tx1", "bg2", "tx2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink" }
            .Select(key => new XAttribute(key, (map ?? SlideDesignProjection.DefaultColorMap)[key]));

    private static XElement WritePresentationTheme(SlideThemeDesign theme)
    {
        var root = DeckTheme();
        var elements = Child(root, "themeElements")!;
        var fonts = Child(elements, "fontScheme")!;
        root.SetAttributeValue("name", theme.Name);
        Child(elements, "clrScheme")!.ReplaceWith(Palette(theme.CurrentColorSchemeName, theme.Colors));
        fonts.SetAttributeValue("name", theme.Name);
        SetFonts(Child(fonts, "majorFont")!, theme.MajorLatinFont, theme.MajorEastAsianFont);
        SetFonts(Child(fonts, "minorFont")!, theme.MinorLatinFont, theme.MinorEastAsianFont);
        if (!theme.ColorSchemes.IsEmpty)
            root.Add(new XElement(A + "extraClrSchemeLst", theme.ColorSchemes.Select(scheme =>
                new XElement(A + "extraClrScheme", Palette(scheme.Name, scheme.Colors),
                    scheme.ColorMap is { } map ? new XElement(A + "clrMap", ColorMapAttributes(map)) : null))));
        return root;

        static XElement Palette(string name, ImmutableDictionary<string, string> values) => new(A + "clrScheme",
            new XAttribute("name", name), SlideDesignProjection.ColorSlots.Select(slot =>
                new XElement(A + slot, new XElement(A + "srgbClr", new XAttribute("val", ColorValue(values[slot]))))));

        static void SetFonts(XElement family, string? latin, string? eastAsian)
        {
            Child(family, "latin")?.SetAttributeValue("typeface", latin ?? "");
            Child(family, "ea")?.SetAttributeValue("typeface", eastAsian ?? "");
            // The seed theme declares a separate Han-script mapping.
            Items(family, "font").Remove();
        }
    }
}
