using System.Globalization;
using Jalium.UI.Data;
using Jalium.UI.Media;
using Jalium.UI.Media.Effects;

namespace Jalium.Works.Sdk.UI;

/// <summary>Maps a reading theme to a display effect for a document viewport.</summary>
public sealed class DocumentReadingEffectConverter : IValueConverter
{
    private static readonly ColorMatrixEffect Dark = CreateEffect(-209f / 255, 236f / 255, chroma: .6f);
    private static readonly ColorMatrixEffect HighContrast = CreateEffect(255f / 196, -48f / 196, chroma: 0);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DocumentReadingTheme theme ? ForPage(theme) : null;

    internal static Effect? ForPage(DocumentReadingTheme theme, Color? paper = null) => theme switch
    {
        DocumentReadingTheme.Dark when paper is not { } color || 54 * color.R + 183 * color.G + 19 * color.B >= 128 * 256 => Dark,
        DocumentReadingTheme.HighContrast => HighContrast,
        _ => null
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;

    private static ColorMatrixEffect CreateEffect(float luminanceScale, float offset, float chroma)
    {
        // Transform luminance and add back chroma. Keep alpha for transparent editor overlays.
        float scale = luminanceScale - chroma;
        float red = scale * (54f / 256);
        float green = scale * (183f / 256);
        float blue = scale * (19f / 256);
        var effect = new ColorMatrixEffect(new ColorMatrix
        {
            M11 = red + chroma, M12 = green, M13 = blue, M15 = offset,
            M21 = red, M22 = green + chroma, M23 = blue, M25 = offset,
            M31 = red, M32 = green, M33 = blue + chroma, M35 = offset,
            M44 = 1
        });
        effect.Freeze();
        return effect;
    }
}

/// <summary>Binds the three reading themes to their order in a choice control.</summary>
public sealed class DocumentReadingThemeIndexConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DocumentReadingTheme theme ? (int)theme : (int)DocumentReadingTheme.Original;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int index && index is >= (int)DocumentReadingTheme.Original and <= (int)DocumentReadingTheme.HighContrast
            ? (DocumentReadingTheme)index : Binding.DoNothing;
}
