namespace Jalium.Works.Engine;

/// <summary>Character declarations at a paragraph level or within a placeholder text run. Null fields inherit.</summary>
public sealed record SlideCharacterFormatting(
    double? PointSize = null, SlidePaint? Color = null, bool? Bold = null, bool? Italic = null,
    bool? Underline = null, string? LatinFont = null, string? EastAsianFont = null)
{
    internal static readonly SlideCharacterFormatting Empty = new();

    internal SlideCharacterFormatting Over(SlideCharacterFormatting? parent) => parent is null ? this : new(
        PointSize ?? parent.PointSize, Color ?? parent.Color, Bold ?? parent.Bold, Italic ?? parent.Italic,
        Underline ?? parent.Underline, LatinFont ?? parent.LatinFont, EastAsianFont ?? parent.EastAsianFont);

    internal static SlideCharacterFormatting FromPlaceholder(SlidePlaceholderFormatting format) => new(
        format.PointSize, format.TextColor is { Value: not null } color ? color : null, format.Bold,
        LatinFont: format.LatinFont, EastAsianFont: format.EastAsianFont);

    internal static SlideCharacterFormatting FromObject(SlideObject item)
    {
        var design = item.Design;
        var inherited = design?.Inherited ?? SlideInheritedFormatting.None;
        var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
        return new(
            PointSize: Local(SlideInheritedFormatting.PointSize) ? item.PointSize : null,
            Color: Local(SlideInheritedFormatting.TextColor) ? design?.TextColor ?? new SlidePaint(item.Color) : null,
            Bold: Local(SlideInheritedFormatting.Bold) ? item.Bold : null,
            LatinFont: Local(SlideInheritedFormatting.LatinFont) ? design?.LatinFont ?? box.LatinFont : null,
            EastAsianFont: Local(SlideInheritedFormatting.EastAsianFont) ? design?.EastAsianFont ?? box.EastAsianFont : null);

        bool Local(SlideInheritedFormatting field) => (inherited & field) == 0;
    }

    internal SlideCharacterFormatting Track(SlideRunStyle before, SlideRunStyle after) => this with
    {
        PointSize = after.PointSize == before.PointSize ? PointSize : after.PointSize,
        Color = (after.Color, after.Theme?.Color) == (before.Color, before.Theme?.Color) ? Color
            : after.Theme?.Color ?? (after.Color is { } color ? new SlidePaint(color) : null),
        Bold = after.Bold == before.Bold ? Bold : after.Bold,
        Italic = after.Italic == before.Italic ? Italic : after.Italic,
        Underline = after.Underline == before.Underline ? Underline : after.Underline,
        LatinFont = (after.LatinFont, after.Theme?.LatinFont) == (before.LatinFont, before.Theme?.LatinFont)
            ? LatinFont : after.Theme?.LatinFont ?? after.LatinFont,
        EastAsianFont = (after.EastAsianFont, after.Theme?.EastAsianFont) == (before.EastAsianFont, before.Theme?.EastAsianFont)
            ? EastAsianFont : after.Theme?.EastAsianFont ?? after.EastAsianFont
    };

    internal SlideCharacterFormatting Scale(double factor) => PointSize is { } size
        ? this with { PointSize = Math.Clamp(Math.Round(size * factor, 2), 1, 400) } : this;

    internal void Validate()
    {
        if (PointSize is { } size && (!double.IsFinite(size) || size is < 1 or > 400) ||
            Color is { Value: null } || !SlideDesignProjection.ValidPaint(Color) ||
            !ValidFont(LatinFont, eastAsian: false) || !ValidFont(EastAsianFont, eastAsian: true))
            throw new InvalidDataException("占位符字符样式中的字号、颜色或字体无效。");
    }

    internal static bool ValidFont(string? font, bool eastAsian) => font is null ||
        font is { Length: > 0 and <= 127 } && !font.Any(char.IsControl) &&
        (!font.StartsWith('+') || (eastAsian ? font is "+mj-ea" or "+mn-ea" : font is "+mj-lt" or "+mn-lt"));
}
