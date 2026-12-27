using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed class SlideDesignProjection
{
    internal const int MaximumArtworkObjects = 512;

    internal static readonly ImmutableArray<string> ColorSlots =
        ["dk1", "lt1", "dk2", "lt2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"];
    internal static readonly ImmutableDictionary<string, string> DefaultColors = ColorSlots.Zip(
        (string[])["#172A24", "#FFFFFF", "#365449", "#F3F6F3", "#247658", "#AD673F", "#4571A1", "#8B7BA5", "#636F55", "#CCAB60", "#2F6290", "#6C5583"])
        .ToImmutableDictionary(pair => pair.First, pair => pair.Second, StringComparer.Ordinal);
    internal static readonly ImmutableDictionary<string, string> DefaultColorMap = new Dictionary<string, string>
    {
        ["bg1"] = "lt1", ["tx1"] = "dk1", ["bg2"] = "lt2", ["tx2"] = "dk2",
        ["accent1"] = "accent1", ["accent2"] = "accent2", ["accent3"] = "accent3", ["accent4"] = "accent4",
        ["accent5"] = "accent5", ["accent6"] = "accent6", ["hlink"] = "hlink", ["folHlink"] = "folHlink"
    }.ToImmutableDictionary(StringComparer.Ordinal);

    internal static readonly ImmutableArray<string> PlaceholderTypes =
        ["title", "body", "ctrTitle", "subTitle", "dt", "sldNum", "ftr", "hdr", "obj", "chart", "tbl", "clipArt", "dgm", "media", "sldImg", "pic"];
    internal static readonly ImmutableArray<string> LayoutTypes =
        ["title", "tx", "twoColTx", "tbl", "txAndChart", "chartAndTx", "dgm", "chart", "txAndClipArt", "clipArtAndTx",
         "titleOnly", "blank", "txAndObj", "objAndTx", "objOnly", "obj", "txAndMedia", "mediaAndTx", "objOverTx",
         "txOverObj", "txAndTwoObj", "twoObjAndTx", "twoObjOverTx", "fourObj", "vertTx", "clipArtAndVertTx",
         "vertTitleAndTx", "vertTitleAndTxOverChart", "twoObj", "objAndTwoObj", "twoObjAndObj", "cust", "secHead",
         "twoTxTwoObj", "objTx", "picTx"];

    private readonly Dictionary<Guid, SlideThemeDesign> _themes = [];
    private readonly Dictionary<Guid, SlideMasterDesign> _masters = [];
    private readonly Dictionary<Guid, SlideLayoutDesign> _layouts = [];
    private readonly Dictionary<Guid, ImmutableArray<SlideObject>> _artwork = [];
    private readonly ImmutableDictionary<int, SlideParagraphFormatting>? _defaultParagraphs;

    internal SlideDesignProjection(PresentationDesign design)
    {
        _defaultParagraphs = design.DefaultParagraphs;
        SlideParagraphFormatting.ValidateLevels(_defaultParagraphs);
        if (design.Themes.IsDefaultOrEmpty || design.Themes.Length > 128 ||
            design.Masters.IsDefaultOrEmpty || design.Masters.Length > 128 ||
            design.Layouts.IsDefaultOrEmpty || design.Layouts.Length > 2048)
            throw new InvalidDataException("演示文稿的主题、母版或版式数量无效。");
        foreach (var theme in design.Themes)
        {
            if (theme is null || theme.Id == Guid.Empty || !_themes.TryAdd(theme.Id, theme) || !Name(theme.Name) ||
                !ValidPalette(theme.Colors) || theme.ColorSchemeName is { } schemeName && !Name(schemeName) ||
                !Font(theme.MajorLatinFont, false) || !Font(theme.MinorLatinFont, false) ||
                !Font(theme.MajorEastAsianFont, false) || !Font(theme.MinorEastAsianFont, false))
                throw new InvalidDataException("演示文稿主题的标识、颜色或字体无效。");
            if (theme.ColorSchemes.IsDefault || theme.ColorSchemes.Length > SlideThemeColorScheme.MaximumCount ||
                theme.ColorSchemes.Any(scheme => scheme is null || !Name(scheme.Name) || !ValidPalette(scheme.Colors) || !ValidMap(scheme.ColorMap)))
                throw new InvalidDataException("主题配色方案的名称、颜色或角色映射无效。");
        }
        foreach (var master in design.Masters)
        {
            if (master is null || master.Id == Guid.Empty || !_masters.TryAdd(master.Id, master) ||
                !_themes.ContainsKey(master.ThemeId) || !Name(master.Name) ||
                !ValidPaint(master.Background) || !ValidMap(master.ColorMap))
                throw new InvalidDataException("幻灯片母版的标识、关系或背景无效。");
            ValidatePlaceholders(master.Placeholders);
            ValidateMasterTextStyle(master.TitleStyle);
            ValidateMasterTextStyle(master.BodyStyle);
            ValidateMasterTextStyle(master.OtherStyle);
            ValidateArtwork(master.Artwork, allowGroups: true);
        }
        foreach (var layout in design.Layouts)
        {
            if (layout is null || layout.Id == Guid.Empty || !_layouts.TryAdd(layout.Id, layout) ||
                !_masters.ContainsKey(layout.MasterId) || !Name(layout.Name) || !LayoutTypes.Contains(layout.Type) ||
                !ValidPaint(layout.Background) || !ValidMap(layout.ColorMap))
                throw new InvalidDataException("幻灯片版式的标识、关系或背景无效。");
            ValidatePlaceholders(layout.Placeholders);
            ValidateArtwork(layout.Artwork, allowGroups: true);
        }
        var parents = design.Layouts.Select(layout => layout.MasterId).ToHashSet();
        if (design.Masters.Any(master => !parents.Contains(master.Id)))
            throw new InvalidDataException("每个幻灯片母版都需要至少一个版式。");
    }

    internal void ValidateSlides(ImmutableArray<Slide> slides)
    {
        if (slides.IsDefault) throw new InvalidDataException("幻灯片列表无效。");
        foreach (var slide in slides)
        {
            if (slide?.Design is { } binding && (!_layouts.ContainsKey(binding.LayoutId) ||
                !ValidPaint(binding.Background) || !ValidMap(binding.ColorMap) ||
                binding.UseMasterColorMap && binding.ColorMap is not null))
                throw new InvalidDataException("幻灯片的原生版式关系或颜色映射无效。");
            if (slide is null || slide.Objects.IsDefault) continue;
            foreach (var shape in SlideObjectTree.All(slide.Objects))
            {
                if (shape?.Design is not { } style) continue;
                if (slide.Design is null || (style.Inherited & ~SlideInheritedFormatting.All) != 0 ||
                    (style.PlaceholderIndex is null) != (style.PlaceholderType is null) ||
                    style.PlaceholderType is { } type && !PlaceholderTypes.Contains(type) ||
                    style.PlaceholderIndex is null && (style.Inherited != SlideInheritedFormatting.None ||
                        style.TextBody is not null || style.Paragraphs is not null) ||
                    !ValidPaint(style.TextColor) || !ValidPaint(style.Fill) || !ValidPaint(style.Line) ||
                    !Font(style.LatinFont, true) || !Font(style.EastAsianFont, true))
                    throw new InvalidDataException("幻灯片对象的母版继承设置无效。");
                style.TextBody?.Validate();
                SlideParagraphFormatting.ValidateLevels(style.Paragraphs);
            }
        }
    }

    internal static void ValidateWithoutDesign(ImmutableArray<Slide> slides)
    {
        if (!slides.IsDefault && slides.Any(slide => slide is not null &&
            (slide.Design is not null || !slide.Objects.IsDefault && SlideObjectTree.All(slide.Objects).Any(shape => shape.Design is not null))))
            throw new InvalidDataException("幻灯片引用了缺失的母版和版式。");
    }

    internal ImmutableArray<Slide> Resolve(ImmutableArray<Slide> slides, double slideWidth, bool preserveFallbackGeometry = false)
    {
        ImmutableArray<Slide>.Builder? changed = null;
        for (int index = 0; index < slides.Length; index++)
        {
            var slide = slides[index];
            var resolved = Resolve(slide, slideWidth, preserveFallbackGeometry);
            if (!ReferenceEquals(resolved, slide)) (changed ??= slides.ToBuilder())[index] = resolved;
        }
        return changed is null ? slides : changed.MoveToImmutable();
    }

    internal Slide Resolve(Slide slide, double slideWidth, bool preserveFallbackGeometry = false)
    {
        if (slide.Design is not { } binding) return slide;
        var layout = _layouts[binding.LayoutId];
        var master = _masters[layout.MasterId];
        var theme = _themes[master.ThemeId];
        var map = binding.UseMasterColorMap ? master.ColorMap : binding.ColorMap ?? layout.ColorMap ?? master.ColorMap;
        string? background = ResolveColor(binding.Background ?? layout.Background ?? master.Background, theme, map) ?? "#FFFFFF";
        int index = -1;
        var objects = SlideObjectTree.Map(slide.Objects, shape =>
        {
            index++;
            var resolved = shape;
            if (shape.Design is { } style)
            {
                var sources = GetFormattingSources(style, layout, master);
                bool hasCharacterSize = preserveFallbackGeometry && style.TextBody is not null &&
                    sources.Paragraph(0, SlideParagraphFormatting.AtLevel(_defaultParagraphs, 0), null, style.Paragraphs)?.Characters?.PointSize is not null;
                resolved = ResolveObject(shape, style, sources.Effective, theme, map, slideWidth, index, preserveFallbackGeometry, hasCharacterSize);
                resolved = ResolveParagraphs(resolved, style, sources, theme, map);
            }
            if (resolved.RichText is { } rich && ResolveRichText(rich, theme, map) is { } text)
                resolved = resolved with { RichText = text };
            return resolved == shape ? shape : resolved;
        });
        var artwork = binding.ShowMasterArtwork
            ? ResolveArtwork(slide.InheritedArtwork, layout.Id) : [];
        return objects == slide.Objects && background == slide.Background && artwork == slide.InheritedArtwork ? slide :
            slide with { Background = background, Objects = objects, InheritedArtwork = artwork };
    }

    private ImmutableArray<SlideObject> ResolveArtwork(ImmutableArray<SlideObject> previous, Guid layoutId)
    {
        if (_artwork.TryGetValue(layoutId, out var resolved))
            return resolved == previous || resolved.SequenceEqual(previous) ? previous : resolved;

        resolved = [.. SlideObjectTree.Project(ResolveArtworkTree(layoutId), includeHidden: false)];
        if (resolved.SequenceEqual(previous)) resolved = previous;
        _artwork.Add(layoutId, resolved);
        return resolved;
    }

    internal ImmutableArray<SlideObject> ResolveArtworkTree(Guid layoutId)
    {
        var layout = _layouts[layoutId];
        var master = _masters[layout.MasterId];
        var theme = _themes[master.ThemeId];
        var upper = ResolveArtworkStyles(layout.Artwork, theme, layout.ColorMap ?? master.ColorMap);
        return layout.ShowMasterArtwork ? ResolveArtworkStyles(master.Artwork, theme, master.ColorMap).AddRange(upper) : upper;
    }

    internal static ImmutableArray<SlideObject> ResolveArtworkStyles(ImmutableArray<SlideObject> artwork,
        SlideThemeDesign theme, ImmutableDictionary<string, string>? map) => SlideObjectTree.Map(artwork, item =>
    {
        var resolved = item.Design is not { } style ? item :
            ResolveObject(item, style, SlidePlaceholderFormatting.Empty, theme, map, width: 0, index: 0);
        return resolved.RichText is { } rich && ResolveRichText(rich, theme, map) is { } projected
            ? resolved with { RichText = projected } : resolved;
    });

    private static SlideRichText? ResolveRichText(SlideRichText rich, SlideThemeDesign theme, ImmutableDictionary<string, string>? map)
    {
        ImmutableArray<SlideRichParagraph>.Builder? paragraphs = null;
        for (int paragraphIndex = 0; paragraphIndex < rich.Paragraphs.Length; paragraphIndex++)
        {
            var paragraph = rich.Paragraphs[paragraphIndex];
            ImmutableArray<SlideTextRun>.Builder? runs = null;
            for (int runIndex = 0; runIndex < paragraph.Runs.Length; runIndex++)
            {
                var run = paragraph.Runs[runIndex];
                if (run.Style is not { Theme: { } source } style) continue;
                var resolved = style with
                {
                    Color = source.Color is null ? style.Color : ResolveColor(source.Color, theme, map),
                    LatinFont = source.LatinFont is null ? style.LatinFont : ResolveFont(source.LatinFont, theme),
                    EastAsianFont = source.EastAsianFont is null ? style.EastAsianFont : ResolveFont(source.EastAsianFont, theme)
                };
                if (resolved != style) (runs ??= paragraph.Runs.ToBuilder())[runIndex] = run with { Style = resolved };
            }
            string? markerColor = ResolveColor(paragraph.BulletAppearance?.Color?.Paint, theme, map);
            string? markerFont = ResolveFont(paragraph.BulletAppearance?.Font?.Family, theme);
            if (runs is not null || markerColor != paragraph.ResolvedBulletColor || markerFont != paragraph.ResolvedBulletFont)
                (paragraphs ??= rich.Paragraphs.ToBuilder())[paragraphIndex] = paragraph with
                {
                    Runs = runs?.MoveToImmutable() ?? paragraph.Runs,
                    ResolvedBulletColor = markerColor, ResolvedBulletFont = markerFont
                };
        }
        return paragraphs is null ? null : new SlideRichText(paragraphs.MoveToImmutable());
    }

    private static SlideObject ResolveObject(SlideObject shape, SlideObjectDesign style, SlidePlaceholderFormatting inherited,
        SlideThemeDesign theme, ImmutableDictionary<string, string>? map, double width, int index,
        bool preserveFallbackGeometry = false, bool hasCharacterSize = false)
    {
        var bounds = Has(SlideInheritedFormatting.Bounds)
            ? inherited.Bounds ?? new(40, 25 + index * 60, Math.Max(1, width - 80), 55) : shape.Bounds;
        double points = inherited.PointSize ?? (IsTitle(style.PlaceholderType) ? 36 : 22);
        if (preserveFallbackGeometry)
        {
            // Undeclared geometry has no parent value to resize. Store the effective value on this slide.
            var fields = style.Inherited;
            if (inherited.Bounds is null && Has(SlideInheritedFormatting.Bounds) && shape.Bounds != bounds)
                fields &= ~SlideInheritedFormatting.Bounds;
            if (inherited.PointSize is null && !hasCharacterSize && Has(SlideInheritedFormatting.PointSize) && shape.PointSize != points)
                fields &= ~SlideInheritedFormatting.PointSize;
            if (fields != style.Inherited) style = style with { Inherited = fields };
        }
        var box = shape.TextBox ?? SlideTextBox.DefaultFor(shape.Kind);
        if (style.TextBody is { } localBody)
        {
            var effective = localBody.Over(inherited.TextBody).Apply(SlideTextBox.DrawingMlDefault with
            {
                LatinFont = box.LatinFont, EastAsianFont = box.EastAsianFont,
                LineSpacingPoints = box.LineSpacingPoints, LineSpacingRatio = box.LineSpacingRatio
            });
            if (preserveFallbackGeometry) style = style with { TextBody = localBody.Track(box, effective) };
            box = preserveFallbackGeometry ? box : effective;
        }
        if (style.LatinFont is not null || style.EastAsianFont is not null ||
            Has(SlideInheritedFormatting.LatinFont) || Has(SlideInheritedFormatting.EastAsianFont))
        {
            box = box with
            {
                LatinFont = FontValue(style.LatinFont, inherited.LatinFont, box.LatinFont, SlideInheritedFormatting.LatinFont, false),
                EastAsianFont = FontValue(style.EastAsianFont, inherited.EastAsianFont, box.EastAsianFont, SlideInheritedFormatting.EastAsianFont, true)
            };
        }
        return shape with
        {
            Design = style,
            Bounds = Has(SlideInheritedFormatting.Bounds) ? bounds : shape.Bounds,
            Rotation = Has(SlideInheritedFormatting.Rotation) ? inherited.Rotation ?? 0 : shape.Rotation,
            PointSize = Has(SlideInheritedFormatting.PointSize) ? points : shape.PointSize,
            Bold = Has(SlideInheritedFormatting.Bold) ? inherited.Bold ?? false : shape.Bold,
            Alignment = Has(SlideInheritedFormatting.Alignment) ? inherited.Alignment ?? ParagraphAlignment.Left : shape.Alignment,
            Color = Paint(style.TextColor, inherited.TextColor, shape.Color, SlideInheritedFormatting.TextColor, "#172A24") ?? "#172A24",
            Fill = Paint(style.Fill, inherited.Fill, shape.Fill, SlideInheritedFormatting.Fill, null),
            Stroke = Paint(style.Line, inherited.Line, shape.Stroke, SlideInheritedFormatting.Line, null),
            TextBox = box == SlideTextBox.DefaultFor(shape.Kind) ? null : box
        };

        bool Has(SlideInheritedFormatting field) => (style.Inherited & field) != 0;
        string? Paint(SlidePaint? local, SlidePaint? parent, string? current, SlideInheritedFormatting field, string? fallback)
            => Has(field) ? parent is null ? fallback : ResolveColor(parent, theme, map)
                : local is null ? current : ResolveColor(local, theme, map);
        string? FontValue(string? local, string? parent, string? current, SlideInheritedFormatting field, bool eastAsian)
            => Has(field) ? ResolveFont(parent ?? (IsTitle(style.PlaceholderType) ? "+mj-" : "+mn-") + (eastAsian ? "ea" : "lt"), theme)
                : local is null ? current : ResolveFont(local, theme);
    }

    private readonly record struct PlaceholderSources(SlidePlaceholderFormatting? Default, SlidePlaceholderFormatting? Master,
        SlidePlaceholderFormatting? Layout)
    {
        internal SlidePlaceholderFormatting Effective
        {
            get
            {
                var inherited = Master?.Over(Default ?? SlidePlaceholderFormatting.Empty) ?? Default ?? SlidePlaceholderFormatting.Empty;
                return Layout?.Over(inherited) ?? inherited;
            }
        }

        internal SlideParagraphFormatting? Paragraph(int level, SlideParagraphFormatting? below, SlideParagraphFormatting? slideDefaults,
            ImmutableDictionary<int, SlideParagraphFormatting>? slide)
        {
            below = Layer(Default, below);
            below = Layer(Master, below);
            below = Layer(Layout, below);
            below = slideDefaults?.Over(below) ?? below;
            return SlideParagraphFormatting.AtLevel(slide, level)?.Over(below) ?? below;

            SlideParagraphFormatting? Layer(SlidePlaceholderFormatting? source, SlideParagraphFormatting? parent)
            {
                if (source is null) return parent;
                var characters = SlideCharacterFormatting.FromPlaceholder(source);
                if (characters != SlideCharacterFormatting.Empty)
                    parent = new SlideParagraphFormatting { Characters = characters }.Over(parent);
                return SlideParagraphFormatting.AtLevel(source.Paragraphs, level)?.Over(parent) ?? parent;
            }
        }
    }

    private static PlaceholderSources GetFormattingSources(SlideObjectDesign style, SlideLayoutDesign layout, SlideMasterDesign master)
    {
        if (style.PlaceholderIndex is not { } index) return default;
        var layoutPlaceholder = layout.Placeholders.FirstOrDefault(item => item.Index == index);
        string? type = layoutPlaceholder?.Type ?? style.PlaceholderType;
        string? parentType = IsTitle(type) ? "title" : type is "obj" or "subTitle" ? "body" : type;
        var masterPlaceholder = master.Placeholders.FirstOrDefault(item => item.Type == type)
            ?? master.Placeholders.FirstOrDefault(item => item.Type == parentType);
        var defaults = IsTitle(type) ? master.TitleStyle :
            type is "obj" or "body" or "subTitle" ? master.BodyStyle : master.OtherStyle;
        return new(defaults, masterPlaceholder?.Formatting, layoutPlaceholder?.Formatting);
    }

    private SlideObject ResolveParagraphs(SlideObject shape, SlideObjectDesign style, PlaceholderSources sources,
        SlideThemeDesign theme, ImmutableDictionary<string, string>? map)
    {
        if (style.PlaceholderIndex is null) return shape;
        var ownCharacters = SlideCharacterFormatting.FromObject(shape);
        var own = ownCharacters == SlideCharacterFormatting.Empty ? null : new SlideParagraphFormatting { Characters = ownCharacters };
        var content = shape.RichText;
        if (content is null)
        {
            if (style.TextBody is null || shape.Kind is not (SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse) ||
                shape.Text.Length == 0 || Paragraph(0) is null ||
                shape.Text.ReplaceLineEndings("\n").Count('\n') >= SlideRichText.MaximumParagraphs)
                return shape;

            content = shape.EditableRichText();
        }

        var effective = new SlideParagraphFormatting?[9];
        var resolved = new bool[9];
        ImmutableArray<SlideRichParagraph>.Builder? changed = null;
        for (int index = 0; index < content.Paragraphs.Length; index++)
        {
            var paragraph = content.Paragraphs[index];
            if (paragraph?.Placeholder is not { } binding) continue;
            int level = binding.Level;
            if ((uint)level >= resolved.Length) throw new InvalidDataException("占位符段落级别无效。");
            if (!resolved[level])
            {
                effective[level] = Paragraph(level);
                resolved[level] = true;
            }
            var format = binding.Local?.Over(effective[level]) ?? effective[level] ?? SlideParagraphFormatting.Empty;
            var next = FormatCharacters(format.Apply(paragraph), format.Characters, binding.EndCharacters);
            if (next != paragraph) (changed ??= content.Paragraphs.ToBuilder())[index] = next;
        }
        if (changed is not null) content = new(changed.MoveToImmutable());
        return content == shape.RichText ? shape : shape with { RichText = content };

        SlideParagraphFormatting? Paragraph(int level) => sources.Paragraph(level,
            SlideParagraphFormatting.AtLevel(_defaultParagraphs, level), own, style.Paragraphs);

        SlideRichParagraph FormatCharacters(SlideRichParagraph paragraph, SlideCharacterFormatting? inherited,
            SlideCharacterFormatting? end)
        {
            var emptyStyle = Style(end?.Over(inherited) ?? inherited);
            ImmutableArray<SlideTextRun>.Builder? runs = null;
            for (int i = 0; i < paragraph.Runs.Length; i++)
            {
                var run = paragraph.Runs[i];
                if (run.LocalFormatting is null && (run.Style is not null || inherited is null)) continue;
                var local = run.LocalFormatting ?? SlideCharacterFormatting.Empty;
                var appearance = Style(local.Over(inherited));
                if (appearance != run.Style || run.LocalFormatting is null)
                    (runs ??= paragraph.Runs.ToBuilder())[i] = run with { Style = appearance, LocalFormatting = local };
            }
            return runs is null && emptyStyle == paragraph.EmptyLineStyle ? paragraph
                : paragraph with { Runs = runs?.MoveToImmutable() ?? paragraph.Runs, EmptyLineStyle = emptyStyle };
        }

        SlideRunStyle? Style(SlideCharacterFormatting? format) => format is null || format == SlideCharacterFormatting.Empty ? null
            : new(format.PointSize, ResolveColor(format.Color, theme, map), format.Bold, format.Italic ?? false, format.Underline ?? false,
                ResolveFont(format.LatinFont, theme), ResolveFont(format.EastAsianFont, theme));
    }

    internal static Slide AssignLayout(Slide slide, SlideLayoutDesign layout)
    {
        var binding = slide.Design is { } current ? current with { LayoutId = layout.Id }
            : new SlideDesignBinding(layout.Id, slide.Background is { } color ? new SlidePaint(color) : null);
        var matched = new HashSet<uint>();
        var shapes = slide.Objects.Select(shape =>
        {
            if (shape.Design is not { PlaceholderIndex: { } index, PlaceholderType: { } type } style) return shape;
            var target = layout.Placeholders.FirstOrDefault(item => item.Index == index && SameRole(item.Type, type) && !matched.Contains(item.Index))
                ?? layout.Placeholders.FirstOrDefault(item => SameRole(item.Type, type) && !matched.Contains(item.Index));
            if (target is null)
                return shape with
                {
                    Design = new(TextColor: style.TextColor, Fill: style.Fill, Line: style.Line,
                        LatinFont: style.LatinFont, EastAsianFont: style.EastAsianFont),
                    RichText = shape.RichText is { } rich && rich.Paragraphs.Any(paragraph => paragraph.Placeholder is not null)
                        ? new(rich.Paragraphs.Select(paragraph => paragraph.Placeholder is null ? paragraph : paragraph with
                        {
                            Placeholder = null,
                            Runs = paragraph.Runs.Select(run => run.LocalFormatting is null ? run : run with { LocalFormatting = null }).ToImmutableArray()
                        }).ToImmutableArray()) : shape.RichText
                };
            matched.Add(target.Index);
            return shape with { Design = style with { PlaceholderIndex = target.Index, PlaceholderType = target.Type } };
        }).ToImmutableArray();
        var ids = SlideObjectTree.All(shapes).Select(shape => shape.Id).ToHashSet();
        return slide with { Design = binding, Objects = shapes.AddRange(CreatePlaceholders(slide.Id, layout, matched, ids)) };
    }

    internal static IEnumerable<SlideObject> CreatePlaceholders(Guid slideId, SlideLayoutDesign layout,
        ISet<uint>? matched = null, ISet<Guid>? existingIds = null)
    {
        foreach (var item in layout.Placeholders)
        {
            if (item.Type is not ("title" or "ctrTitle" or "body" or "obj" or "subTitle") ||
                matched?.Contains(item.Index) == true) continue;
            string key = $"layout:{layout.Id:D}:{item.Index}";
            string scope = slideId.ToString("D");
            Guid id = StableIds.From(scope, key);
            int suffix = 0;
            while (existingIds?.Add(id) == false) id = StableIds.From(scope, $"{key}:{++suffix}");
            yield return new SlideObject(id, SlideObjectKind.Text, new(0, 0, 1, 1))
            {
                Design = new(item.Index, item.Type, SlideInheritedFormatting.All) { TextBody = SlideTextBodyFormatting.Empty }
            };
        }
    }

    internal static Slide TrackLocalEdits(Slide edited, Slide previous)
    {
        if (ReferenceEquals(edited, previous) || edited.Design is null) return edited;
        if (edited.Design == previous.Design && edited.Background != previous.Background)
            edited = edited with { Design = edited.Design with { Background = new SlidePaint(edited.Background) } };
        if (edited.Objects == previous.Objects || edited.Objects.IsDefault) return edited;
        var old = new Dictionary<Guid, SlideObject>(previous.Objects.Length);
        foreach (var shape in SlideObjectTree.All(previous.Objects)) old.TryAdd(shape.Id, shape);
        var objects = SlideObjectTree.Map(edited.Objects, shape =>
        {
            if (shape.Design is not { } style || !old.TryGetValue(shape.Id, out var original) || style != original.Design)
                return shape;
            var fields = style.Inherited;
            Clear(shape.Bounds != original.Bounds, SlideInheritedFormatting.Bounds);
            Clear(shape.Rotation != original.Rotation, SlideInheritedFormatting.Rotation);
            Clear(shape.PointSize != original.PointSize, SlideInheritedFormatting.PointSize);
            Clear(shape.Bold != original.Bold, SlideInheritedFormatting.Bold);
            Clear(shape.Alignment != original.Alignment, SlideInheritedFormatting.Alignment);
            Clear(shape.Color != original.Color, SlideInheritedFormatting.TextColor);
            Clear(shape.Fill != original.Fill, SlideInheritedFormatting.Fill);
            Clear(shape.Stroke != original.Stroke, SlideInheritedFormatting.Line);
            Clear(shape.TextBox?.LatinFont != original.TextBox?.LatinFont, SlideInheritedFormatting.LatinFont);
            Clear(shape.TextBox?.EastAsianFont != original.TextBox?.EastAsianFont, SlideInheritedFormatting.EastAsianFont);
            var local = style with
            {
                Inherited = fields,
                TextBody = style.TextBody is { } body && shape.TextBox != original.TextBox
                    ? body.Track(shape.TextBox ?? SlideTextBox.DefaultFor(shape.Kind),
                        original.TextBox ?? SlideTextBox.DefaultFor(original.Kind)) : style.TextBody,
                TextColor = shape.Color == original.Color ? style.TextColor : new SlidePaint(shape.Color),
                Fill = shape.Fill == original.Fill ? style.Fill : new SlidePaint(shape.Fill),
                Line = shape.Stroke == original.Stroke ? style.Line : new SlidePaint(shape.Stroke),
                LatinFont = shape.TextBox?.LatinFont == original.TextBox?.LatinFont ? style.LatinFont : shape.TextBox?.LatinFont,
                EastAsianFont = shape.TextBox?.EastAsianFont == original.TextBox?.EastAsianFont ? style.EastAsianFont : shape.TextBox?.EastAsianFont
            };
            var previousRich = original.RichText;
            if (previousRich is null && shape.RichText is not null && style.TextBody is not null)
                previousRich = original.EditableRichText();
            var rich = TrackParagraphEdits(shape.RichText, previousRich);
            return local == style && rich == shape.RichText ? shape : shape with { Design = local, RichText = rich };

            void Clear(bool editedField, SlideInheritedFormatting field)
            {
                if (editedField) fields &= ~field;
            }
        });
        return objects == edited.Objects ? edited : edited with { Objects = objects };
    }

    private static SlideRichText? TrackParagraphEdits(SlideRichText? current, SlideRichText? previous)
    {
        if (current is null || previous is null || current == previous) return current;
        var declarations = new Dictionary<SlidePlaceholderParagraph, SlideRichParagraph>();
        foreach (var paragraph in previous.Paragraphs)
            if (paragraph.Placeholder is { } binding) declarations.TryAdd(binding, paragraph);
        if (declarations.Count == 0) return current;

        ImmutableArray<SlideRichParagraph>.Builder? changed = null;
        for (int index = 0; index < current.Paragraphs.Length; index++)
        {
            var paragraph = current.Paragraphs[index];
            if (paragraph?.Placeholder is not { } binding || !declarations.TryGetValue(binding, out var original)) continue;
            var local = binding.Local ?? SlideParagraphFormatting.Empty;
            var updated = local.Track(paragraph, original);
            if (updated != local)
                (changed ??= current.Paragraphs.ToBuilder())[index] = paragraph with { Placeholder = binding with { Local = updated } };
        }
        return changed is null ? current : new(changed.MoveToImmutable());
    }

    internal static bool IsTitle(string? type) => type is "title" or "ctrTitle";
    private static bool SameRole(string first, string second) => first == second || IsTitle(first) && IsTitle(second);
    internal static bool IsRgb(string? color) => color is { Length: 7 } && color[0] == '#' && color.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    internal static bool ValidPaint(SlidePaint? paint) => paint is null ||
        (paint.FromTheme ? paint.Value is { } role && (ColorSlots.Contains(role) || DefaultColorMap.ContainsKey(role))
            : paint.Value is null || IsRgb(paint.Value)) &&
        (paint.Adjustments.IsDefaultOrEmpty || paint.Value is not null && paint.Adjustments.Length <= 16 &&
            paint.Adjustments.All(item => Enum.IsDefined(item.Kind) && item.Amount is >= 0 and <= 100_000));

    private static bool Name(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 256 && !name.Any(char.IsControl);
    private static bool Font(string? name, bool allowReference) => name is null || name is { Length: > 0 and <= 127 } &&
        !name.Any(char.IsControl) && (name[0] != '+' || allowReference && name is "+mj-lt" or "+mn-lt" or "+mj-ea" or "+mn-ea");
    private static bool ValidMap(ImmutableDictionary<string, string>? map) => map is null ||
        map.Count == DefaultColorMap.Count && map.All(pair => DefaultColorMap.ContainsKey(pair.Key) && ColorSlots.Contains(pair.Value));
    private static bool ValidPalette(ImmutableDictionary<string, string>? palette) => palette is not null &&
        palette.Count == ColorSlots.Length && palette.All(pair => ColorSlots.Contains(pair.Key) && IsRgb(pair.Value));

    private static void ValidatePlaceholders(ImmutableArray<SlidePlaceholderDefinition> placeholders)
    {
        if (placeholders.IsDefault || placeholders.Length > 512) throw new InvalidDataException("母版占位符数量超出范围。");
        var ids = new HashSet<uint>();
        foreach (var placeholder in placeholders)
        {
            if (placeholder is null || !ids.Add(placeholder.Index) || placeholder.Index == uint.MaxValue ||
                !PlaceholderTypes.Contains(placeholder.Type) || placeholder.Formatting is null)
                throw new InvalidDataException("母版占位符的类型或标识无效。");
            ValidateFormatting(placeholder.Formatting);
        }
    }

    internal static void ValidateArtwork(ImmutableArray<SlideObject> artwork, bool allowGroups = false)
    {
        if (artwork.IsDefault || artwork.Length > MaximumArtworkObjects)
            throw new InvalidDataException("母版装饰数量超出范围。");
        var ids = new HashSet<Guid>();
        foreach (var shape in SlideObjectTree.All(artwork))
        {
            if (ids.Count == MaximumArtworkObjects) throw new InvalidDataException("母版装饰数量超出范围。");
            bool isGroup = shape.Kind == SlideObjectKind.Group;
            if (shape.Id == Guid.Empty || !ids.Add(shape.Id) || !SlideObjectTree.ValidFrame(shape.Bounds) ||
                (!isGroup && (shape.Bounds.Width <= 0 || shape.Bounds.Height <= 0)) ||
                shape.Kind is not (SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or
                    SlideObjectKind.Line or SlideObjectKind.Image or SlideObjectKind.Group) ||
                isGroup != (shape.Group is not null) ||
                shape.Group is { } group && (!allowGroups || !SlideObjectTree.ValidName(group.Name) ||
                    !SlideObjectTree.ValidFrame(group.ChildBounds) ||
                    group.Children.IsDefaultOrEmpty || shape.Text != "" || shape.TextBox is not null || shape.Design is not null) ||
                shape.Text is null || shape.Text.Length > 8192 || !IsRgb(shape.Color) ||
                shape.Fill is { } fill && !IsRgb(fill) || shape.Stroke is { } line && !IsRgb(line) ||
                shape.Effects is not null && !SlideShapeEffects.HasContainer(shape) ||
                shape.RichText is not null || shape.ClickAction is not null || shape.Table is not null || shape.Chart is not null || shape.Media is not null ||
                shape.AlternateText is null || shape.AlternateText.Length > 4096 ||
                (shape.Kind == SlideObjectKind.Image ? !ValidArtworkImage(shape) : shape.AssetId is not null || shape.Visual is not null ||
                    shape.Crop is not null || shape.PictureOpacity is not null || shape.OriginalPictureAssetId is not null ||
                    shape.HasPictureOutline || !shape.PictureMaskAdjustments.IsDefaultOrEmpty) ||
                shape.Design is { } style && (style.PlaceholderIndex is not null || style.PlaceholderType is not null ||
                    style.Inherited != SlideInheritedFormatting.None ||
                    !ValidPaint(style.TextColor) || !ValidPaint(style.Fill) || !ValidPaint(style.Line) ||
                    !Font(style.LatinFont, true) || !Font(style.EastAsianFont, true)))
                throw new InvalidDataException("母版装饰的几何或格式无效。");
            ValidateFormatting(new(Rotation: shape.Rotation, PointSize: shape.PointSize, Bold: shape.Bold, Alignment: shape.Alignment));
            shape.TextBox?.Validate();
        }
    }

    private static bool ValidArtworkImage(SlideObject shape) => (shape.AssetId is not null || shape.Visual is not null) &&
        (shape.Visual is null || shape.Visual.Kind == SlideVisualKind.Svg) && (shape.Crop is null || shape.Crop.IsValid) &&
        (shape.PictureOpacity is null or >= 0 and <= 1) && SlidePictureGeometry.ValidMask(shape);

    internal static void ValidateArtworkResources(PresentationDesign design, ImmutableDictionary<Guid, RasterAsset> assets,
        ImmutableDictionary<Guid, SlideVisualAsset> visuals)
    {
        ValidateArtworkResources(design.ArtworkObjects(), assets, visuals);
        SlidePictureAssets.ValidateBullets(SlidePictureAssets.Bullets(design), assets);
    }

    internal static void ValidateArtworkResources(IEnumerable<SlideObject> artwork, ImmutableDictionary<Guid, RasterAsset> assets,
        ImmutableDictionary<Guid, SlideVisualAsset> visuals)
    {
        foreach (var item in artwork)
        {
            if (item.AssetId is { } assetId && !assets.ContainsKey(assetId))
                throw new InvalidDataException("母版或版式图片缺少对应的资源。");
            if (!SlidePictureAssets.ValidOriginal(item, assets))
                throw new InvalidDataException("母版或版式图片的原图资源无效。");
            SlidePictureAssets.ValidateBullets(SlidePictureAssets.Bullets(item), assets);
            item.Visual?.Validate(visuals);
        }
    }

    private static void ValidateMasterTextStyle(SlidePlaceholderFormatting? format)
    {
        if (format?.TextBody is not null)
            throw new InvalidDataException("文本框属性需要设置在母版或版式的具体占位符上。");
        ValidateFormatting(format);
    }

    private static void ValidateFormatting(SlidePlaceholderFormatting? format)
    {
        if (format is null) return;
        if (format.Bounds is { } bounds && (!double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
            bounds.Width is < 1 or > 14_400 || bounds.Height is < 1 or > 14_400 ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)) ||
            format.Rotation is { } rotation && !double.IsFinite(rotation) ||
            format.PointSize is { } points && (!double.IsFinite(points) || points is < 1 or > 400) ||
            format.Alignment is { } alignment && !Enum.IsDefined(alignment) ||
            !ValidPaint(format.TextColor) || !ValidPaint(format.Fill) || !ValidPaint(format.Line) ||
            !Font(format.LatinFont, true) || !Font(format.EastAsianFont, true))
            throw new InvalidDataException("母版占位符的几何或格式无效。");
        format.TextBody?.Validate();
        SlideParagraphFormatting.ValidateLevels(format.Paragraphs);
    }

    internal static string? ResolveFont(string? name, SlideThemeDesign theme) => name switch
    {
        "+mj-lt" => theme.MajorLatinFont, "+mn-lt" => theme.MinorLatinFont,
        "+mj-ea" => theme.MajorEastAsianFont, "+mn-ea" => theme.MinorEastAsianFont, _ => name
    };

    internal static string? ResolveColor(SlidePaint? paint, SlideThemeDesign theme, ImmutableDictionary<string, string>? map)
    {
        if (paint?.Value is not { } value) return null;
        if (paint.FromTheme)
        {
            string slot = (map ?? DefaultColorMap).GetValueOrDefault(value, value);
            value = theme.Colors.GetValueOrDefault(slot, "#172A24");
        }
        return paint.Adjustments.IsDefaultOrEmpty ? value : SlideThemeColors.Apply(value, paint.Adjustments);
    }
}
