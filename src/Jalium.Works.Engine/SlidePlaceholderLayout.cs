using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>AutoFit settings declared together in a DrawingML text body.</summary>
public sealed record SlideTextAutoFit(SlideTextFit Mode, double FontScale = 1, double LineSpaceReduction = 0);

/// <summary>Text body attributes declared by a master, layout, or slide placeholder. Null fields inherit.</summary>
public sealed record SlideTextBodyFormatting(
    double? LeftInset = null, double? TopInset = null, double? RightInset = null, double? BottomInset = null,
    SlideTextAnchor? Anchor = null, bool? Wrap = null, SlideTextAutoFit? AutoFit = null,
    int? Columns = null, double? ColumnGap = null)
{
    /// <summary>Text direction declared at this level. Null follows the parent placeholder.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideTextDirection? Direction { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RightToLeftColumns { get; init; }

    internal static readonly SlideTextBodyFormatting Empty = new();

    internal SlideTextBodyFormatting Over(SlideTextBodyFormatting? parent) => parent is null ? this : new(
        LeftInset ?? parent.LeftInset, TopInset ?? parent.TopInset, RightInset ?? parent.RightInset, BottomInset ?? parent.BottomInset,
        Anchor ?? parent.Anchor, Wrap ?? parent.Wrap, AutoFit ?? parent.AutoFit, Columns ?? parent.Columns, ColumnGap ?? parent.ColumnGap)
    {
        Direction = Direction ?? parent.Direction,
        RightToLeftColumns = RightToLeftColumns ?? parent.RightToLeftColumns
    };

    internal SlideTextBox Apply(SlideTextBox box) => box with
    {
        LeftInset = LeftInset ?? box.LeftInset, TopInset = TopInset ?? box.TopInset,
        RightInset = RightInset ?? box.RightInset, BottomInset = BottomInset ?? box.BottomInset,
        Anchor = Anchor ?? box.Anchor, Wrap = Wrap ?? box.Wrap,
        Fit = AutoFit?.Mode ?? box.Fit, FontScale = AutoFit?.FontScale ?? box.FontScale,
        LineSpaceReduction = AutoFit?.LineSpaceReduction ?? box.LineSpaceReduction,
        Columns = Columns ?? box.Columns, ColumnGap = ColumnGap ?? box.ColumnGap,
        Direction = Direction ?? box.Direction, RightToLeftColumns = RightToLeftColumns ?? box.RightToLeftColumns
    };

    internal SlideTextBodyFormatting Track(SlideTextBox current, SlideTextBox previous) => this with
    {
        LeftInset = current.LeftInset != previous.LeftInset ? current.LeftInset : LeftInset,
        TopInset = current.TopInset != previous.TopInset ? current.TopInset : TopInset,
        RightInset = current.RightInset != previous.RightInset ? current.RightInset : RightInset,
        BottomInset = current.BottomInset != previous.BottomInset ? current.BottomInset : BottomInset,
        Anchor = current.Anchor != previous.Anchor ? current.Anchor : Anchor,
        Wrap = current.Wrap != previous.Wrap ? current.Wrap : Wrap,
        Columns = current.Columns != previous.Columns ? current.Columns : Columns,
        ColumnGap = current.ColumnGap != previous.ColumnGap ? current.ColumnGap : ColumnGap,
        Direction = current.Direction != previous.Direction ? current.Direction : Direction,
        RightToLeftColumns = current.RightToLeftColumns != previous.RightToLeftColumns ? current.RightToLeftColumns : RightToLeftColumns,
        AutoFit = (current.Fit, current.FontScale, current.LineSpaceReduction) ==
            (previous.Fit, previous.FontScale, previous.LineSpaceReduction) ? AutoFit :
            current.Fit == SlideTextFit.Default ? null : new(current.Fit, current.FontScale, current.LineSpaceReduction)
    };

    internal SlideTextBodyFormatting Scale(double factor) => this with
    {
        LeftInset = LeftInset * factor, RightInset = RightInset * factor,
        TopInset = TopInset * factor, BottomInset = BottomInset * factor,
        ColumnGap = ColumnGap * factor
    };

    internal void Validate()
    {
        if (AutoFit is { Mode: SlideTextFit.Default })
            throw new InvalidDataException("要继承自动调整设置，请省略本地值。");
        Apply(SlideTextBox.DrawingMlDefault).Validate();
    }
}

/// <summary>A line spacing value in points or as a multiplier of natural line height.</summary>
public sealed record SlideParagraphLineSpacing(double Value, bool InPoints = false);

/// <summary>A list marker declaration. None explicitly cancels an inherited marker.</summary>
public sealed record SlideParagraphBullet(SlideBulletKind Kind, string Character = "•", int? StartAt = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SlideNumberingScheme Numbering { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlidePictureBullet? PictureBullet { get; init; }
}

/// <summary>Paragraph layout overrides at a DrawingML list level.</summary>
public sealed record SlideParagraphFormatting(
    ParagraphAlignment? Alignment = null, double? LeftIndent = null, double? RightIndent = null,
    double? FirstLineIndent = null, double? SpaceBefore = null, double? SpaceAfter = null,
    SlideParagraphLineSpacing? LineSpacing = null, SlideParagraphBullet? Bullet = null)
{
    /// <summary>Key for the default paragraph style. Levels zero through eight can override it.</summary>
    public const int DefaultLevel = -1;
    internal static readonly SlideParagraphFormatting Empty = new();

    /// <summary>Default character declarations for the paragraph. Unset fields inherit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideCharacterFormatting? Characters { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideBulletAppearance? BulletAppearance { get; init; }

    internal SlideParagraphFormatting Over(SlideParagraphFormatting? parent) => parent is null ? this : new(
        Alignment ?? parent.Alignment, LeftIndent ?? parent.LeftIndent, RightIndent ?? parent.RightIndent,
        FirstLineIndent ?? parent.FirstLineIndent, SpaceBefore ?? parent.SpaceBefore, SpaceAfter ?? parent.SpaceAfter,
        LineSpacing ?? parent.LineSpacing, Bullet ?? parent.Bullet)
    {
        Characters = Characters?.Over(parent.Characters) ?? parent.Characters,
        BulletAppearance = BulletAppearance?.Over(parent.BulletAppearance) ?? parent.BulletAppearance
    };

    internal SlideRichParagraph Apply(SlideRichParagraph paragraph) => paragraph with
    {
        Alignment = Alignment, LeftIndent = LeftIndent ?? 0, RightIndent = RightIndent ?? 0,
        FirstLineIndent = FirstLineIndent ?? 0, SpaceBefore = SpaceBefore ?? 0, SpaceAfter = SpaceAfter ?? 0,
        LineSpacingPoints = LineSpacing is { InPoints: true } absolute ? absolute.Value : null,
        LineSpacingRatio = LineSpacing is { InPoints: false } relative ? relative.Value : null,
        Bullet = Bullet?.Kind ?? SlideBulletKind.None, BulletCharacter = Bullet?.Character ?? "•", StartAt = Bullet?.StartAt,
        Numbering = Bullet?.Numbering ?? SlideNumberingScheme.ArabicPeriod, BulletAppearance = BulletAppearance,
        PictureBullet = Bullet?.PictureBullet
    };

    internal SlideParagraphFormatting Track(SlideRichParagraph current, SlideRichParagraph previous) => this with
    {
        Alignment = current.Alignment != previous.Alignment ? current.Alignment : Alignment,
        LeftIndent = current.LeftIndent != previous.LeftIndent ? current.LeftIndent : LeftIndent,
        RightIndent = current.RightIndent != previous.RightIndent ? current.RightIndent : RightIndent,
        FirstLineIndent = current.FirstLineIndent != previous.FirstLineIndent ? current.FirstLineIndent : FirstLineIndent,
        SpaceBefore = current.SpaceBefore != previous.SpaceBefore ? current.SpaceBefore : SpaceBefore,
        SpaceAfter = current.SpaceAfter != previous.SpaceAfter ? current.SpaceAfter : SpaceAfter,
        LineSpacing = (current.LineSpacingPoints, current.LineSpacingRatio) == (previous.LineSpacingPoints, previous.LineSpacingRatio)
            ? LineSpacing : ReadSpacing(current) ?? new(1),
        Bullet = current.BulletDeclaration() == previous.BulletDeclaration() ? Bullet : current.BulletDeclaration(),
        BulletAppearance = SlideBulletAppearance.Track(current.BulletAppearance, previous.BulletAppearance, BulletAppearance)
    };

    internal static SlideParagraphLineSpacing? ReadSpacing(SlideRichParagraph paragraph) =>
        paragraph.LineSpacingPoints is { } points ? new(points, InPoints: true)
        : paragraph.LineSpacingRatio is { } ratio ? new(ratio) : null;

    internal SlideParagraphFormatting Scale(double factor) => this with
    {
        LeftIndent = LeftIndent * factor, RightIndent = RightIndent * factor, FirstLineIndent = FirstLineIndent * factor,
        SpaceBefore = SpaceBefore * factor, SpaceAfter = SpaceAfter * factor,
        LineSpacing = LineSpacing is { InPoints: true } spacing ? spacing with { Value = spacing.Value * factor } : LineSpacing,
        Characters = Characters?.Scale(factor), BulletAppearance = BulletAppearance?.Scale(factor)
    };

    internal static SlideParagraphFormatting? AtLevel(ImmutableDictionary<int, SlideParagraphFormatting>? styles, int level)
    {
        var basis = styles?.GetValueOrDefault(DefaultLevel);
        return styles?.GetValueOrDefault(level)?.Over(basis) ?? basis;
    }

    internal static void ValidateLevels(ImmutableDictionary<int, SlideParagraphFormatting>? styles)
    {
        if (styles is null) return;
        if (styles.Any(entry => entry.Key is < DefaultLevel or > 8 || entry.Value is null))
            throw new InvalidDataException("幻灯片段落级别必须在 1–9 级之间。");
        foreach (var format in styles.Values) format.Validate();
    }

    internal void Validate()
    {
        if (Bullet is { Character: null }) throw new InvalidDataException("项目符号缺少字符值。");
        Characters?.Validate();
        SlideRichText.ValidateFormatting(Apply(new SlideRichParagraph([])));
    }
}

/// <summary>Native list level and local paragraph declarations for a slide placeholder.</summary>
public sealed record SlidePlaceholderParagraph(int Level = 0, SlideParagraphFormatting? Local = null)
{
    /// <summary>Character declarations stored at the paragraph terminator.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideCharacterFormatting? EndCharacters { get; init; }
}
