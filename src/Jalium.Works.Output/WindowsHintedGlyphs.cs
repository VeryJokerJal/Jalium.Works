using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.Versioning;

namespace Jalium.Works.Output;

internal readonly record struct HintedGlyphMask(int Left, int Top, DecodedRaster? Image)
{
    internal const int OutlineThreshold = 14;

    internal Matrix3x2 Place(Vector2 deviceBaseline) => Matrix3x2.CreateTranslation(
        MathF.Floor(deviceBaseline.X + .5f) + Left, MathF.Floor(deviceBaseline.Y + .5f) + Top);
}

internal static class GrayscaleGlyphCoverage
{
    private static readonly byte[][] Tables = Enumerable.Range(0, 8).Select(CreateTable).ToArray();

    internal static ReadOnlySpan<byte> ForColor(uint argb)
    {
        int gray = (54 * Quantize((byte)(argb >> 16)) + 183 * Quantize((byte)(argb >> 8)) + 19 * Quantize((byte)argb)) >> 8;
        return Tables[gray >> 5];
    }

    private static int Quantize(int channel) => ((channel >> 5) * 255 + 3) / 7;

    private static byte[] CreateTable(int bucket)
    {
        double ink = Quantize(bucket << 5) / 255d, background = 1 - ink;
        double lightInk = ToLinear(ink), lightBackground = ToLinear(background);
        var table = new byte[256];
        for (int level = 0; level < table.Length; level++)
        {
            // Preserve the apparent weight of hinted strokes when RGB channels blend in sRGB.
            double coverage = level / 255d;
            coverage += .5 * lightBackground * coverage * (1 - coverage);
            double light = lightBackground + coverage * (lightInk - lightBackground);
            double opacity = (ToSrgb(light) - background) / (ink - background);
            table[level] = (byte)(Math.Clamp(opacity, 0, 1) * 255 + .5);
        }
        return table;

        static double ToLinear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        static double ToSrgb(double value) => value <= .0031308 ? value * 12.92 : 1.055 * Math.Pow(value, 1 / 2.4) - .055;
    }
}

/// <summary>Retains bounded, axis-aligned DirectWrite grayscale masks for fixed-page raster output.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsHintedGlyphs : IDisposable
{
    private const int MaximumMasks = 8_192, MaximumMaskBytes = 16 * 1024 * 1024;
    private readonly WindowsFontIdentity.TextShaper _session;
    private readonly Dictionary<ManagedOpenTypeFace, WindowsFontIdentity.TextShaper.Face> _fonts = [];
    private readonly Dictionary<(ManagedOpenTypeFace, ushort, float, uint), HintedGlyphMask> _masks = [];
    private int _maskBytes;

    private WindowsHintedGlyphs(WindowsFontIdentity.TextShaper session) => _session = session;

    internal static bool TryCreate([NotNullWhen(true)] out WindowsHintedGlyphs? result)
    {
        result = WindowsFontIdentity.TextShaper.TryCreate(out var session) ? new(session) : null;
        return result is not null;
    }

    internal bool TryGetMask(ManagedOpenTypeFace font, ushort glyph, float effectiveEm, uint argb, out HintedGlyphMask mask,
        PreviewGlyphCache.Frame? cache = null)
    {
        mask = default;
        if (!(effectiveEm >= .5f && effectiveEm < HintedGlyphMask.OutlineThreshold) || glyph >= font.GlyphCount ||
            !font.CanReadOutlines || font.IsVariable || HasBitmapOrColorGlyphs(font)) return false;
        if (argb >> 24 == 0) return true;

        var key = (font, glyph, effectiveEm, argb);
        if (_masks.TryGetValue(key, out mask)) return true;
        if (_masks.Count >= MaximumMasks) return false;
        if (cache?.Mask(font, glyph, effectiveEm, argb) is { } existing)
        {
            int sizeInBytes = existing.Image?.Pixels.Length ?? 0;
            if (sizeInBytes > MaximumMaskBytes - _maskBytes) return false;
            _maskBytes += sizeInBytes;
            mask = existing;
            _masks.Add(key, mask);
            return true;
        }
        if (!_fonts.TryGetValue(font, out var face))
        {
            if (!_session.TryOpenFont(font.SourceData.Span, font.CollectionIndex, out face)) return false;
            _fonts.Add(font, face);
        }

        var (size, symmetric) = RasterProfile(font, effectiveEm);
        if (!_session.TryRasterizeGlyph(face, glyph, size, symmetric, out var coverage)) return false;
        if (!coverage.Alpha.Any(value => value != 0))
        {
            if (font.GetGlyphBounds(glyph) is { } outline && outline.XMin < outline.XMax && outline.YMin < outline.YMax)
                return false;
            _masks.Add(key, mask);
            return true;
        }

        int bytes = coverage.Alpha.Length * 4;
        if (bytes > MaximumMaskBytes - _maskBytes) return false;
        byte[] rgba = new byte[bytes];
        byte red = (byte)(argb >> 16), green = (byte)(argb >> 8), blue = (byte)argb, opacity = (byte)(argb >> 24);
        var lookup = GrayscaleGlyphCoverage.ForColor(argb);
        for (int index = 0; index < coverage.Alpha.Length; index++)
        {
            int alpha = (lookup[coverage.Alpha[index]] * opacity + 127) / 255;
            if (alpha == 0) continue;
            int offset = index * 4;
            rgba[offset] = red;
            rgba[offset + 1] = green;
            rgba[offset + 2] = blue;
            rgba[offset + 3] = (byte)alpha;
        }
        mask = new(coverage.Left, coverage.Top, new(coverage.Width, coverage.Height, rgba, HasAlpha: true));
        _maskBytes += bytes;
        _masks.Add(key, mask);
        cache?.Store(font, glyph, effectiveEm, argb, mask);
        return true;
    }

    private static bool HasBitmapOrColorGlyphs(ManagedOpenTypeFace face) => face.TableTags.Any(tag => tag is
        0x434F4C52 or 0x43424454 or 0x43424C43 or 0x45424454 or 0x45424C43 or 0x45425343 or 0x73626978 or 0x53564720);

    private static (float Size, bool Symmetric) RasterProfile(ManagedOpenTypeFace font, float pixels)
    {
        const uint gaspTag = 0x67617370, maxpTag = 0x6D617870;
        float rounded = MathF.Floor(pixels * 64 + .5f) / 64;
        var gasp = font.GetTable(gaspTag).Span;
        if (gasp.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(gasp) >= 1)
        {
            int count = BinaryPrimitives.ReadUInt16BigEndian(gasp[2..]);
            int nearest = (int)MathF.Floor(rounded + .5f);
            for (int index = 0; index < count && index < (gasp.Length - 4) / 4; index++)
            {
                var range = gasp[(4 + 4 * index)..];
                if (nearest <= BinaryPrimitives.ReadUInt16BigEndian(range))
                    return (pixels, (BinaryPrimitives.ReadUInt16BigEndian(range[2..]) & 8) != 0);
            }
        }
        var maxp = font.GetTable(maxpTag).Span;
        bool hinted = maxp.Length >= 32 && BinaryPrimitives.ReadUInt32BigEndian(maxp) == 0x00010000 &&
            BinaryPrimitives.ReadUInt16BigEndian(maxp[26..]) != 0;
        return hinted ? (rounded, false) : (pixels, true);
    }

    public void Dispose() => _session.Dispose();
}
