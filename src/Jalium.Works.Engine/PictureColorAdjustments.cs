using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Non-destructive picture adjustments. Brightness and contrast range from −1 to 1.</summary>
public readonly record struct PictureColorAdjustments(double Brightness = 0, double Contrast = 0, bool Grayscale = false)
{
    internal bool IsValid => Brightness is >= -1 and <= 1 && Contrast is >= -1 and <= 1;
    internal bool IsIdentity => this == default;
}

internal sealed class PictureColorTransform(PictureColorAdjustments adjustments)
{
    private readonly byte[] _levels = CreateLevels(adjustments);

    internal SlideSvgDrawing Apply(SlideSvgDrawing drawing) => drawing with
    {
        Paths = drawing.Paths.Select(path => path with
        {
            Fill = path.Fill is { } fill ? Apply(fill) : null,
            Stroke = path.Stroke is { } stroke ? stroke with { Argb = Apply(stroke.Argb) } : null
        }).ToImmutableArray()
    };

    internal void Apply(Span<byte> pixels, bool blueFirst = false, CancellationToken cancellationToken = default)
    {
        int redIndex = blueFirst ? 2 : 0;
        int blueIndex = blueFirst ? 0 : 2;
        for (int index = 0; index < pixels.Length; index += 4)
        {
            if ((index & 32767) == 0) cancellationToken.ThrowIfCancellationRequested();
            var (red, green, blue) = Map(pixels[index + redIndex], pixels[index + 1], pixels[index + blueIndex]);
            pixels[index + redIndex] = red;
            pixels[index + 1] = green;
            pixels[index + blueIndex] = blue;
        }
    }

    private uint Apply(uint color)
    {
        var (red, green, blue) = Map((byte)(color >> 16), (byte)(color >> 8), (byte)color);
        return (color & 0xff000000u) | (uint)(red << 16 | green << 8 | blue);
    }

    private (byte Red, byte Green, byte Blue) Map(byte red, byte green, byte blue)
    {
        if (!adjustments.Grayscale) return (_levels[red], _levels[green], _levels[blue]);
        byte gray = _levels[(int)Math.Round(.2126 * red + .7152 * green + .0722 * blue)];
        return (gray, gray, gray);
    }

    private static byte[] CreateLevels(PictureColorAdjustments adjustments)
    {
        var levels = new byte[256];
        // Keep neutral gray at the center of the contrast curve. Endpoints remain well-defined at ±100%.
        double gain = adjustments.Contrast < 0 ? 1 + adjustments.Contrast : 1 / Math.Max(.001, 1 - adjustments.Contrast);
        for (int value = 0; value < levels.Length; value++)
        {
            double contrasted = Math.Clamp(.5 + (value / 255d - .5) * gain, 0, 1);
            levels[value] = (byte)Math.Round(Math.Clamp(contrasted + adjustments.Brightness, 0, 1) * 255);
        }
        return levels;
    }
}
