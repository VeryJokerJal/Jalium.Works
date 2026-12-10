using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideColorAdjustmentKind { Tint, Shade, LuminanceMultiplier, LuminanceOffset }

public readonly record struct SlideColorAdjustment(SlideColorAdjustmentKind Kind, int Amount);

/// <summary>A direct sRGB color, a theme slot, or an explicit transparent paint.</summary>
public sealed record SlidePaint(string? Value, bool FromTheme = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<SlideColorAdjustment> Adjustments { get; init; }

    public static SlidePaint None { get; } = new(Value: null);
}

public sealed record SlideThemeDesign(Guid Id, string Name, ImmutableDictionary<string, string> Colors,
    string? MajorLatinFont = null, string? MinorLatinFont = null,
    string? MajorEastAsianFont = null, string? MinorEastAsianFont = null)
{
    /// <summary>The DrawingML name of the currently applied palette. An unset name follows the theme name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ColorSchemeName { get; init; }

    /// <summary>Saved color schemes and their optional role mappings.</summary>
    public ImmutableArray<SlideThemeColorScheme> ColorSchemes { get; init; } = [];

    [JsonIgnore]
    public string CurrentColorSchemeName => ColorSchemeName ?? Name;
}

/// <summary>A full DrawingML palette and its optional mapping from semantic color roles to slots.</summary>
public sealed record SlideThemeColorScheme(string Name, ImmutableDictionary<string, string> Colors,
    ImmutableDictionary<string, string>? ColorMap = null)
{
    internal const int MaximumCount = 128;

    internal bool SameAs(SlideThemeColorScheme other) => Name == other.Name &&
        SameValues(Colors, other.Colors) && SameValues(ColorMap, other.ColorMap);

    internal static bool SameValues(ImmutableDictionary<string, string>? left, ImmutableDictionary<string, string>? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null && left.Count == right.Count &&
        left.All(pair => right.TryGetValue(pair.Key, out var value) && pair.Value == value);
}

/// <summary>Unset fields inherit from the next level of the presentation design.</summary>
public sealed record SlidePlaceholderFormatting(LogicalBounds? Bounds = null, double? Rotation = null,
    double? PointSize = null, bool? Bold = null, ParagraphAlignment? Alignment = null,
    SlidePaint? TextColor = null, SlidePaint? Fill = null, SlidePaint? Line = null,
    string? LatinFont = null, string? EastAsianFont = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideTextBodyFormatting? TextBody { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<int, SlideParagraphFormatting>? Paragraphs { get; init; }

    internal static SlidePlaceholderFormatting Empty { get; } = new();

    internal SlidePlaceholderFormatting Over(SlidePlaceholderFormatting inherited) => new(
        Bounds ?? inherited.Bounds, Rotation ?? inherited.Rotation, PointSize ?? inherited.PointSize, Bold ?? inherited.Bold,
        Alignment ?? inherited.Alignment, TextColor ?? inherited.TextColor, Fill ?? inherited.Fill, Line ?? inherited.Line,
        LatinFont ?? inherited.LatinFont, EastAsianFont ?? inherited.EastAsianFont)
    {
        TextBody = TextBody?.Over(inherited.TextBody) ?? inherited.TextBody
    };
}

public sealed record SlidePlaceholderDefinition(uint Index, string Type, SlidePlaceholderFormatting Formatting);

public sealed record SlideMasterDesign(Guid Id, string Name, Guid ThemeId,
    ImmutableArray<SlidePlaceholderDefinition> Placeholders, SlidePaint? Background = null,
    ImmutableDictionary<string, string>? ColorMap = null)
{
    public SlidePlaceholderFormatting? TitleStyle { get; init; }
    public SlidePlaceholderFormatting? BodyStyle { get; init; }
    public SlidePlaceholderFormatting? OtherStyle { get; init; }
    public ImmutableArray<SlideObject> Artwork { get; init; } = [];
}

public sealed record SlideLayoutDesign(Guid Id, string Name, Guid MasterId,
    ImmutableArray<SlidePlaceholderDefinition> Placeholders, SlidePaint? Background = null,
    ImmutableDictionary<string, string>? ColorMap = null, string Type = "blank")
{
    public bool ShowMasterArtwork { get; init; } = true;
    public ImmutableArray<SlideObject> Artwork { get; init; } = [];
}

public sealed record PresentationDesign(ImmutableArray<SlideThemeDesign> Themes,
    ImmutableArray<SlideMasterDesign> Masters, ImmutableArray<SlideLayoutDesign> Layouts)
{
    /// <summary>Fallback paragraph declarations for all layouts in a presentation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<int, SlideParagraphFormatting>? DefaultParagraphs { get; init; }

    internal IEnumerable<SlideObject> ArtworkObjects() => Masters.SelectMany(master => SlideObjectTree.All(master.Artwork))
        .Concat(Layouts.SelectMany(layout => SlideObjectTree.All(layout.Artwork)));
}

public sealed record SlideDesignBinding(Guid LayoutId, SlidePaint? Background = null,
    ImmutableDictionary<string, string>? ColorMap = null, bool UseMasterColorMap = false, bool ShowMasterArtwork = true);

[Flags]
public enum SlideInheritedFormatting
{
    None = 0,
    Bounds = 1,
    Rotation = 2,
    PointSize = 4,
    Bold = 8,
    Alignment = 16,
    TextColor = 32,
    Fill = 64,
    Line = 128,
    LatinFont = 256,
    EastAsianFont = 512,
    All = Bounds | Rotation | PointSize | Bold | Alignment | TextColor | Fill | Line | LatinFont | EastAsianFont
}

/// <summary>Source bindings for fields projected into a slide object's effective appearance.</summary>
public sealed record SlideObjectDesign(uint? PlaceholderIndex = null, string? PlaceholderType = null,
    SlideInheritedFormatting Inherited = SlideInheritedFormatting.None,
    SlidePaint? TextColor = null, SlidePaint? Fill = null, SlidePaint? Line = null,
    string? LatinFont = null, string? EastAsianFont = null)
{
    /// <summary>A declaration with null fields follows the assigned layout. Null retains legacy fixed body formatting.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideTextBodyFormatting? TextBody { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<int, SlideParagraphFormatting>? Paragraphs { get; init; }
}

/// <summary>Updates the design catalog and the slides that use it in one undoable edit.</summary>
public sealed record SetPresentationDesign(PresentationDesign Design, Guid? InitialLayoutId = null) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<RasterAsset> AddAssets { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<SlideVisualAsset> AddVisualAssets { get; init; }

    /// <summary>Maps layouts removed by this edit to the surviving layouts that will replace them on slides.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<Guid, Guid>? ReplacementLayouts { get; init; }

    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("当前文档不是演示文稿。");
        ArgumentNullException.ThrowIfNull(Design);
        var projector = new SlideDesignProjection(Design);
        if (!AddAssets.IsDefaultOrEmpty)
            foreach (var asset in AddAssets) asset.Validate();
        var assets = AddAssets.IsDefaultOrEmpty ? deck.Assets : deck.Assets.SetItems(AddAssets.Select(asset => KeyValuePair.Create(asset.Id, asset)));
        var visuals = AddVisualAssets.IsDefaultOrEmpty ? deck.VisualAssets
            : deck.VisualAssets.SetItems(AddVisualAssets.Select(asset => KeyValuePair.Create(asset.Id, asset)));
        SlideDesignProjection.ValidateArtworkResources(Design, assets, visuals);
        var slides = ReassignSlides(deck);
        if (InitialLayoutId is { } id)
        {
            if (!Design.Layouts.Any(layout => layout.Id == id))
                throw new InvalidOperationException("找不到初始幻灯片版式。");
            slides = slides.Select(slide => slide.Design is null
                ? slide with { Design = new(id, slide.Background is { } color ? new SlidePaint(color) : null) } : slide).ToImmutableArray();
        }
        projector.ValidateSlides(slides);
        slides = SlideConnectorGeometry.Reconcile(projector.Resolve(slides, deck.Width), deck.Slides);
        var previousArtwork = deck.Design?.ArtworkObjects().ToArray() ?? [];
        var leaveRaster = SlidePictureAssets.References(previousArtwork, deck.Design)
            .Concat(AddAssets.IsDefaultOrEmpty ? [] : AddAssets.Select(asset => asset.Id)).ToArray();
        var leaveVector = previousArtwork.Select(item => item.Visual?.AssetId).OfType<Guid>()
            .Concat(AddVisualAssets.IsDefaultOrEmpty ? [] : AddVisualAssets.Select(asset => asset.Id)).ToArray();
        if (leaveRaster.Length != 0 || leaveVector.Length != 0)
        {
            var objects = deck.SourceObjects(slides, Design).ToArray();
            var rasterIds = SlidePictureAssets.References(objects, Design).ToHashSet();
            var vectorIds = objects.Select(item => item.Visual?.AssetId).OfType<Guid>().ToHashSet();
            assets = assets.RemoveRange(leaveRaster.Where(id => !rasterIds.Contains(id)));
            visuals = visuals.RemoveRange(leaveVector.Where(id => !vectorIds.Contains(id)));
        }
        if (!ReferenceEquals(assets, deck.Assets)) DocumentValidation.AssetBudget(assets);
        if (!ReferenceEquals(visuals, deck.VisualAssets)) SlideVisualAsset.ValidateAssets(visuals);
        DocumentValidation.Slides(slides, assets, deck.MediaAssets, visuals);
        return deck.Design == Design && deck.Slides.SequenceEqual(slides) && ReferenceEquals(assets, deck.Assets) &&
            ReferenceEquals(visuals, deck.VisualAssets) ? deck : deck with { Design = Design, Slides = slides, Assets = assets, VisualAssets = visuals };
    }

    private ImmutableArray<Slide> ReassignSlides(PresentationDocument deck)
    {
        if (ReplacementLayouts is not { IsEmpty: false } replacements) return deck.Slides;
        var oldLayouts = deck.Design?.Layouts.Select(layout => layout.Id).ToHashSet() ?? [];
        var surviving = Design.Layouts.ToDictionary(layout => layout.Id);
        foreach (var (old, replacement) in replacements)
            if (!oldLayouts.Contains(old) || surviving.ContainsKey(old) || !surviving.ContainsKey(replacement))
                throw new InvalidDataException("移除的版式必须指定仍保留在文稿中的替代版式。");

        return deck.Slides.Select(slide => slide.Design is { } binding && replacements.TryGetValue(binding.LayoutId, out var replacement)
            ? SlideDesignProjection.AssignLayout(slide, surviving[replacement]) : slide).ToImmutableArray();
    }
}

public enum SlideArtworkLayer { Master, Layout }

/// <summary>Replaces a master or layout's ordered artwork and publishes its image assets in one revision.</summary>
public sealed record SetPresentationArtwork(Guid DesignId, SlideArtworkLayer Layer, ImmutableArray<SlideObject> Artwork,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<RasterAsset> AddAssets = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<SlideVisualAsset> AddVisualAssets = default) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [DesignId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument { Design: { } design } deck)
            throw new InvalidOperationException("演示文稿没有可用的母版和版式。");
        if (Artwork.IsDefault) throw new InvalidDataException("缺少母版或版式的装饰列表。");
        var updated = Layer switch
        {
            SlideArtworkLayer.Master => ReplaceMaster(design),
            SlideArtworkLayer.Layout => ReplaceLayout(design),
            _ => throw new InvalidDataException("母版图片的编辑范围无效。")
        };
        return new SetPresentationDesign(updated) { AddAssets = AddAssets, AddVisualAssets = AddVisualAssets }.Apply(deck);
    }

    private PresentationDesign ReplaceMaster(PresentationDesign design)
    {
        var master = design.Masters.FirstOrDefault(item => item.Id == DesignId)
            ?? throw new EditConflictException("指定的幻灯片母版不存在。");
        return master.Artwork.SequenceEqual(Artwork) ? design : design with { Masters = design.Masters.Replace(master, master with { Artwork = Artwork }) };
    }

    private PresentationDesign ReplaceLayout(PresentationDesign design)
    {
        var layout = design.Layouts.FirstOrDefault(item => item.Id == DesignId)
            ?? throw new EditConflictException("指定的幻灯片版式不存在。");
        return layout.Artwork.SequenceEqual(Artwork) ? design : design with { Layouts = design.Layouts.Replace(layout, layout with { Artwork = Artwork }) };
    }
}

/// <summary>Changes the native layout relationship, retaining local overrides on matching placeholders.</summary>
public sealed record SetPresentationSlideLayout(Guid SlideId, Guid LayoutId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SlideId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument { Design: { } design } deck)
            throw new InvalidOperationException("演示文稿没有可用的母版和版式。");
        var layout = design.Layouts.FirstOrDefault(item => item.Id == LayoutId)
            ?? throw new InvalidOperationException("指定的幻灯片版式不存在。");
        var slide = deck.Slides.FirstOrDefault(item => item.Id == SlideId)
            ?? throw new InvalidOperationException("指定的幻灯片不存在。");
        if (slide.Design?.LayoutId == LayoutId) return deck;

        var assigned = SlideDesignProjection.AssignLayout(slide, layout);
        var resolved = SlideConnectorGeometry.ReconcileSlide(slide, new SlideDesignProjection(design).Resolve(assigned, deck.Width));
        var slides = deck.Slides.Replace(slide, resolved);
        DocumentValidation.Slides(slides, deck.Assets, deck.MediaAssets, deck.VisualAssets);
        return deck with { Slides = slides };
    }
}
