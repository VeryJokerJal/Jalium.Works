using System.Numerics;

namespace Jalium.Works.Output;

/// <summary>Builds grayscale device masks for supported TrueType glyphs before a page is written.</summary>
internal sealed class LinuxHintedGlyphs
{
    private const int MaximumEdge = 64, Samples = 4;
    private const int MaximumSizes = 32, MaximumMasks = 8_192, MaximumMaskBytes = 16 * 1024 * 1024;
    private readonly Dictionary<(ManagedOpenTypeFace Face, int Size), LinuxTrueTypeHinting> _sizes = [];
    private readonly Dictionary<(ManagedOpenTypeFace Face, int Size, ushort Glyph, uint Color), HintedGlyphMask> _masks = [];
    private FixedRasterSurface? _samplingSurface;
    private int _maskBytes;

    internal bool TryGetMask(ManagedOpenTypeFont font, ushort glyph, float em, uint argb, out HintedGlyphMask mask,
        PreviewGlyphCache.Frame? cache = null)
    {
        mask = default;
        if (!LinuxTrueTypeHinting.SupportsSize(em)) return false;
        int pixelsPerEm = ManagedOpenTypeFace.GridFitMetrics.PixelsPerEm(em);
        var key = (font.Face, pixelsPerEm, glyph, argb);
        if (_masks.TryGetValue(key, out mask)) return true;
        if (_masks.Count >= MaximumMasks) return false;
        var size = (font.Face, pixelsPerEm);
        if (!_sizes.TryGetValue(size, out var hinter))
        {
            if (_sizes.Count >= MaximumSizes || !font.TryCreateLinuxHinting(em, out hinter)) return false;
            _sizes.Add(size, hinter);
        }
        if (cache?.Mask(font.Face, glyph, pixelsPerEm, argb) is { } existing)
        {
            int bytes = existing.Image?.Pixels.Length ?? 0;
            if (bytes > MaximumMaskBytes - _maskBytes) return false;
            _maskBytes += bytes;
            mask = existing;
        }
        else
        {
            if (!hinter.TryOutline(glyph, out var outline) || !TryRasterize(outline, argb, out mask)) return false;
            cache?.Store(font.Face, glyph, pixelsPerEm, argb, mask);
        }
        _masks.Add(key, mask);
        return true;
    }

    private bool TryRasterize(OpenTypeOutline outline, uint argb, out HintedGlyphMask mask)
    {
        mask = default;
        if (outline.Contours.Length == 0) return true;
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        foreach (var contour in outline.Contours)
        foreach (var point in contour)
        {
            minX = Math.Min(minX, point.X);
            maxX = Math.Max(maxX, point.X);
            minY = Math.Min(minY, point.Y);
            maxY = Math.Max(maxY, point.Y);
        }
        int left = (int)MathF.Floor(minX), top = (int)MathF.Floor(-maxY);
        int width = (int)MathF.Ceiling(maxX) - left, height = (int)MathF.Ceiling(-minY) - top;
        if (width is < 1 or > MaximumEdge || height is < 1 or > MaximumEdge ||
            width * height * 4 > MaximumMaskBytes - _maskBytes) return false;

        var path = WordGlyphPath.Create(outline);
        const int samplesPerEdge = MaximumEdge * Samples;
        var surface = _samplingSurface ??= new(samplesPerEdge, samplesPerEdge);
        surface.Clear(0);
        try
        {
            surface.DrawPath(path, Matrix3x2.CreateScale(Samples, -Samples) * Matrix3x2.CreateTranslation(-left * Samples, -top * Samples),
                0xFF000000, null, false);
        }
        catch (InvalidDataException) { return false; }

        byte red = (byte)(argb >> 16), green = (byte)(argb >> 8), blue = (byte)argb, opacity = (byte)(argb >> 24);
        var table = GrayscaleGlyphCoverage.ForColor(argb);
        var rgba = new byte[width * height * 4];
        var samples = surface.Pixels;
        bool visible = false;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int sum = 0;
            for (int row = 0; row < Samples; row++)
            for (int column = 0; column < Samples; column++)
                sum += samples[((y * Samples + row) * samplesPerEdge + x * Samples + column) * 4 + 3];
            int average = (sum + Samples * Samples / 2) / (Samples * Samples);
            int alpha = (table[average] * opacity + 127) / 255;
            if (alpha == 0) continue;
            int at = (y * width + x) * 4;
            rgba[at] = red;
            rgba[at + 1] = green;
            rgba[at + 2] = blue;
            rgba[at + 3] = (byte)alpha;
            visible = true;
        }
        if (!visible) return false;
        _maskBytes += rgba.Length;
        mask = new(left, top, new(width, height, rgba, HasAlpha: true));
        return true;
    }
}
