namespace Jalium.Works.Sdk;

/// <summary>Chooses a color palette for the fixed-page document reading preview.</summary>
public enum DocumentReadingTheme
{
    Original,
    Dark,
    HighContrast
}

internal static class ReadingPagePalette
{
    internal static byte[] Recolor(ReadOnlySpan<byte> source, int width, int height, int stride, bool redFirst,
        DocumentReadingTheme theme, CancellationToken token)
    {
        if (theme is not (DocumentReadingTheme.Dark or DocumentReadingTheme.HighContrast))
            throw new ArgumentOutOfRangeException(nameof(theme));

        token.ThrowIfCancellationRequested();
        int packedStride = checked(width * 4);
        var converted = GC.AllocateUninitializedArray<byte>(checked(packedStride * height));
        int redIndex = redFirst ? 0 : 2;
        int blueIndex = redFirst ? 2 : 0;
        bool dark = theme == DocumentReadingTheme.Dark;

        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            var input = source.Slice(row * stride, packedStride);
            var output = converted.AsSpan(row * packedStride, packedStride);
            for (int pixel = 0; pixel < output.Length; pixel += 4)
            {
                int alpha = input[pixel + 3];
                int red = input[pixel + redIndex];
                int green = input[pixel + 1];
                int blue = input[pixel + blueIndex];
                if (alpha < 255)
                {
                    // The original preview displays straight-alpha pixels over white paper.
                    red = OverWhite(red, alpha);
                    green = OverWhite(green, alpha);
                    blue = OverWhite(blue, alpha);
                }

                int luminance = (54 * red + 183 * green + 19 * blue + 128) >> 8;
                if (dark)
                {
                    int tone = 27 + (209 * (255 - luminance) + 127) / 255;
                    int lighter = Math.Max(red, Math.Max(green, blue)) - luminance;
                    int darker = luminance - Math.Min(red, Math.Min(green, blue));
                    // A common chroma scale retains the hue and keeps every channel in gamut.
                    int chromaScale = 208;
                    if (lighter > 0) chromaScale = Math.Min(chromaScale, (255 - tone) * 256 / lighter);
                    if (darker > 0) chromaScale = Math.Min(chromaScale, tone * 256 / darker);
                    output[pixel + redIndex] = MapChannel(red, luminance, tone, chromaScale);
                    output[pixel + 1] = MapChannel(green, luminance, tone, chromaScale);
                    output[pixel + blueIndex] = MapChannel(blue, luminance, tone, chromaScale);
                }
                else
                {
                    // Expand the tonal range while retaining intermediate antialiasing samples.
                    byte tone = (byte)(Math.Clamp(luminance - 56, 0, 168) * 255 / 168);
                    output[pixel] = output[pixel + 1] = output[pixel + 2] = tone;
                }
                output[pixel + 3] = 255;
            }
        }
        return converted;
    }

    private static int OverWhite(int channel, int alpha) => 255 - ((255 - channel) * alpha + 127) / 255;

    private static byte MapChannel(int channel, int luminance, int tone, int chromaScale) =>
        (byte)(tone + (((channel - luminance) * chromaScale + 128) >> 8));
}
