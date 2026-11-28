using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

internal static class SlideThemeColors
{
    internal static string Apply(string color, ImmutableArray<SlideColorAdjustment> adjustments)
    {
        var (red, green, blue) = Parse(color);
        foreach (var adjustment in adjustments)
        {
            double factor = adjustment.Amount / 100_000d;
            if (adjustment.Kind == SlideColorAdjustmentKind.Shade)
                (red, green, blue) = (red * factor, green * factor, blue * factor);
            else if (adjustment.Kind == SlideColorAdjustmentKind.Tint)
                (red, green, blue) = (1 - (1 - red) * factor, 1 - (1 - green) * factor, 1 - (1 - blue) * factor);
            else
                (red, green, blue) = adjustment.Kind == SlideColorAdjustmentKind.LuminanceOffset
                    ? AdjustLuminance(red, green, blue, 1, factor) : AdjustLuminance(red, green, blue, factor, 0);
        }
        return Format(red, green, blue);
    }

    internal static string AdjustLightness(string color, double scale, double offset)
    {
        var (red, green, blue) = Parse(color);
        (red, green, blue) = AdjustLuminance(red, green, blue, scale, offset);
        return Format(red, green, blue);
    }

    private static (double R, double G, double B) Parse(string color)
    {
        int rgb = int.Parse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ((rgb >> 16) / 255d, (rgb >> 8 & 255) / 255d, (rgb & 255) / 255d);
    }

    private static string Format(double red, double green, double blue)
    {
        return $"#{Byte(red):X2}{Byte(green):X2}{Byte(blue):X2}";
        static int Byte(double value) => (int)Math.Round(Math.Clamp(value, 0, 1) * 255);
    }

    private static (double R, double G, double B) AdjustLuminance(double red, double green, double blue, double scale, double offset)
    {
        double min = Math.Min(red, Math.Min(green, blue)), max = Math.Max(red, Math.Max(green, blue));
        double luminance = (max + min) / 2;
        double changed = Math.Clamp(luminance * scale + offset, 0, 1);
        double range = max - min;
        if (range == 0) return (changed, changed, changed);
        double saturation = range / (1 - Math.Abs(2 * luminance - 1));
        double newRange = (1 - Math.Abs(2 * changed - 1)) * saturation;
        double newMin = changed - newRange / 2;
        return (Move(red), Move(green), Move(blue));

        double Move(double channel) => newMin + (channel - min) / range * newRange;
    }
}
