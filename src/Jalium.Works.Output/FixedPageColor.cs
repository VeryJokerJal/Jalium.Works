using System.Globalization;

namespace Jalium.Works.Output;

internal static class FixedPageColor
{
    internal const uint Black = 0xff000000;
    internal const uint White = 0xffffffff;
    internal const uint Transparent = 0;

    internal static uint Rgb(byte red, byte green, byte blue, byte alpha = 255) =>
        (uint)alpha << 24 | (uint)red << 16 | (uint)green << 8 | blue;

    internal static uint Parse(string? value, uint fallback)
    {
        var hex = value.AsSpan().Trim().TrimStart('#');
        if (hex.Length is 6 or 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint full))
            return hex.Length == 6 ? full | Black : full;
        if (hex.Length is not (3 or 4) ||
            !uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint compact))
            return fallback;

        uint expanded = hex.Length == 3 ? Black : 0;
        for (int channel = 0; channel < hex.Length; channel++)
        {
            uint nibble = (compact >> (channel * 4)) & 15;
            expanded |= (nibble * 17) << (channel * 8);
        }
        return expanded;
    }

    internal static uint Grayscale(uint argb)
    {
        int red = (byte)(argb >> 16), green = (byte)(argb >> 8), blue = (byte)argb;
        byte gray = (byte)((299 * red + 587 * green + 114 * blue) / 1000);
        return Rgb(gray, gray, gray, (byte)(argb >> 24));
    }

    internal static NativePdfColor Pdf(uint argb) =>
        new((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb, (byte)(argb >> 24));

    internal static uint Interpolate(uint first, uint last, double amount)
    {
        return Rgb(Component(16), Component(8), Component(0), Component(24));

        byte Component(int shift)
        {
            int start = (byte)(first >> shift), end = (byte)(last >> shift);
            return (byte)Math.Round(start + (end - start) * amount);
        }
    }
}
