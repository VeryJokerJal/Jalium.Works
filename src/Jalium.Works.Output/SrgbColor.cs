using System.Globalization;

namespace Jalium.Works.Output;

/// <summary>Eight-bit, unassociated sRGB. ARGB packs the opacity into the high byte.</summary>
public readonly record struct SrgbColor(byte Red, byte Green, byte Blue, byte Alpha = 255)
{
    public uint Argb => (uint)Alpha << 24 | (uint)Red << 16 | (uint)Green << 8 | Blue;
    public string Hex => Alpha == 255 ? $"#{Red:X2}{Green:X2}{Blue:X2}" : $"#{Argb:X8}";
    public static SrgbColor White => new(255, 255, 255);
    public static SrgbColor FromArgb(uint argb) => new((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb, (byte)(argb >> 24));

    /// <summary>Accepts #RRGGBB and #AARRGGBB. An omitted alpha is opaque.</summary>
    public static bool TryParse(string? text, out SrgbColor value)
    {
        value = default;
        var hex = text.AsSpan().Trim();
        if (hex.Length is not (7 or 9) || hex[0] != '#' ||
            !uint.TryParse(hex[1..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var packed)) return false;
        value = FromArgb(hex.Length == 7 ? packed | 0xff000000u : packed);
        return true;
    }

    /// <summary>The fixed-page grayscale policy uses encoded-channel luma and preserves opacity.</summary>
    public SrgbColor Grayscale()
    {
        byte gray = (byte)((299 * Red + 587 * Green + 114 * Blue) / 1000);
        return new(gray, gray, gray, Alpha);
    }

    /// <summary>Source over backdrop in encoded sRGB, with a single rounding step per channel.</summary>
    public SrgbColor Over(SrgbColor backdrop)
    {
        if (Alpha == 0) return backdrop;
        if (Alpha == 255 || backdrop.Alpha == 0) return this;
        int source = Alpha * 255, destination = backdrop.Alpha * (255 - Alpha);
        int total = source + destination;
        return new(Channel(Red, backdrop.Red), Channel(Green, backdrop.Green), Channel(Blue, backdrop.Blue),
            (byte)((total + 127) / 255));

        byte Channel(int front, int back) => (byte)((front * source + back * destination + total / 2) / total);
    }

    /// <summary>Measures two rendered samples on the same opaque paper. Lab uses the sRGB D65 reference white.</summary>
    public SrgbDifference Compare(SrgbColor other, SrgbColor? paper = null)
    {
        var background = paper ?? White;
        if (background.Alpha != 255) throw new ArgumentException("色差比较需要不透明的底色。", nameof(paper));
        var first = Over(background);
        var second = other.Over(background);
        var a = first.Lab();
        var b = second.Lab();
        double dl = a.L - b.L, da = a.A - b.A, db = a.B - b.B;
        return new(Math.Max(Math.Abs(first.Red - second.Red),
            Math.Max(Math.Abs(first.Green - second.Green), Math.Abs(first.Blue - second.Blue))),
            Math.Sqrt(dl * dl + da * da + db * db));
    }

    private (double L, double A, double B) Lab()
    {
        double r = Linear(Red), g = Linear(Green), b = Linear(Blue);
        double x = Response((.4124564 * r + .3575761 * g + .1804375 * b) / .9504700);
        double y = Response(.2126729 * r + .7151522 * g + .0721750 * b);
        double z = Response((.0193339 * r + .1191920 * g + .9503041 * b) / 1.0888300);
        return (116 * y - 16, 500 * (x - y), 200 * (y - z));

        static double Linear(byte channel)
        {
            double v = channel / 255d;
            return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
        }

        static double Response(double value) => value > 216d / 24389
            ? Math.Cbrt(value) : ((24389d / 27) * value + 16) / 116;
    }
}

public readonly record struct SrgbDifference(int MaxChannelError, double DeltaE76);
