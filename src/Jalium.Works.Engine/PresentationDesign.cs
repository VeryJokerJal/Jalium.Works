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
    string? MajorEastAsianFont = null, string? MinorEastAsianFont = null);

/// <summary>Unset fields inherit from the next level of the presentation design.</summary>
public sealed record SlidePlaceholderFormatting(LogicalBounds? Bounds = null, double? Rotation = null,
    double? PointSize = null, bool? Bold = null, ParagraphAlignment? Alignment = null,
    SlidePaint? TextColor = null, SlidePaint? Fill = null, SlidePaint? Line = null,
    string? LatinFont = null, string? EastAsianFont = null)
{
    internal static SlidePlaceholderFormatting Empty { get; } = new();

    internal SlidePlaceholderFormatting Over(SlidePlaceholderFormatting inherited) => new(
        Bounds ?? inherited.Bounds, Rotation ?? inherited.Rotation, PointSize ?? inherited.PointSize, Bold ?? inherited.Bold,
        Alignment ?? inherited.Alignment, TextColor ?? inherited.TextColor, Fill ?? inherited.Fill, Line ?? inherited.Line,
        LatinFont ?? inherited.LatinFont, EastAsianFont ?? inherited.EastAsianFont);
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
    ImmutableArray<SlideMasterDesign> Masters, ImmutableArray<SlideLayoutDesign> Layouts);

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
    string? LatinFont = null, string? EastAsianFont = null);

/// <summary>Updates the design catalog and the slides that use it in one undoable edit.</summary>
public sealed record SetPresentationDesign(PresentationDesign Design, Guid? InitialLayoutId = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("当前文档不是演示文稿。");
        ArgumentNullException.ThrowIfNull(Design);
        var projector = new SlideDesignProjection(Design);
        var slides = deck.Slides;
        if (InitialLayoutId is { } id)
        {
            if (!Design.Layouts.Any(layout => layout.Id == id))
                throw new InvalidOperationException("找不到初始幻灯片版式。");
            slides = slides.Select(slide => slide.Design is null
                ? slide with { Design = new(id, slide.Background is { } color ? new SlidePaint(color) : null) } : slide).ToImmutableArray();
        }
        projector.ValidateSlides(slides);
        slides = projector.Resolve(slides, deck.Width);
        return deck.Design == Design && deck.Slides.SequenceEqual(slides) ? deck : deck with { Design = Design, Slides = slides };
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

        var assignment = slide.Design is { } binding ? binding with { LayoutId = LayoutId }
            : new SlideDesignBinding(LayoutId, slide.Background is { } color ? new SlidePaint(color) : null);
        var assigned = SlideDesignProjection.AssignLayout(slide, assignment, layout);
        var resolved = new SlideDesignProjection(design).Resolve(assigned, deck.Width);
        var slides = deck.Slides.Replace(slide, resolved);
        DocumentValidation.Slides(slides, deck.Assets, deck.MediaAssets, deck.VisualAssets);
        return deck with { Slides = slides };
    }
}
