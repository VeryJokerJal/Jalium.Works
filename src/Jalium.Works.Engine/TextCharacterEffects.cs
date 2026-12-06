namespace Jalium.Works.Engine;

/// <summary>Positions text relative to the run's base font size.</summary>
public enum TextBaseline { Normal, Superscript, Subscript }

/// <summary>The Word text highlight colors. None clears inherited highlighting.</summary>
public enum TextHighlightColor
{
    None, Yellow, Cyan, Green, Magenta, Blue, Red, DarkBlue, DarkCyan, DarkGreen,
    DarkMagenta, DarkRed, DarkYellow, DarkGray, LightGray, Black, White
}

internal static class TextCharacterEffects
{
    internal static bool Valid(TextHighlightColor? highlight, double? spacing, TextBaseline? baseline) =>
        (highlight is null || Enum.IsDefined(highlight.Value)) &&
        (spacing is null || double.IsFinite(spacing.Value) && spacing.Value is >= int.MinValue / 20d and <= int.MaxValue / 20d) &&
        (baseline is null || Enum.IsDefined(baseline.Value));

    internal static string? Color(TextHighlightColor? highlight) => highlight switch
    {
        TextHighlightColor.Yellow => "#FFFF00",
        TextHighlightColor.Cyan => "#00FFFF",
        TextHighlightColor.Green => "#00FF00",
        TextHighlightColor.Magenta => "#FF00FF",
        TextHighlightColor.Blue => "#0000FF",
        TextHighlightColor.Red => "#FF0000",
        TextHighlightColor.DarkBlue => "#000080",
        TextHighlightColor.DarkCyan => "#008080",
        TextHighlightColor.DarkGreen => "#008000",
        TextHighlightColor.DarkMagenta => "#800080",
        TextHighlightColor.DarkRed => "#800000",
        TextHighlightColor.DarkYellow => "#808000",
        TextHighlightColor.DarkGray => "#808080",
        TextHighlightColor.LightGray => "#C0C0C0",
        TextHighlightColor.Black => "#000000",
        TextHighlightColor.White => "#FFFFFF",
        _ => null
    };
}
