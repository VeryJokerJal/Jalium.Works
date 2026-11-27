using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Jalium.Works.Output;

internal sealed record WindowsGlyphMask(int Left, int Top, int Width, int Height, byte[] Alpha);

internal static unsafe partial class WindowsFontIdentity
{
    internal sealed partial class TextShaper
    {
        internal bool TryRasterizeGlyph(Face face, ushort glyph, float pixelsPerEm, bool symmetric,
            [NotNullWhen(true)] out WindowsGlyphMask? mask)
        {
            mask = null;
            if (_factory == 0 || !float.IsFinite(pixelsPerEm) || pixelsPerEm is <= 0 or > 32) return false;
            var run = new GlyphRun(face.Pointer, pixelsPerEm, 1, &glyph, null, null, 0, 0);
            nint analysis = 0;
            try
            {
                const int natural = 4, naturalSymmetric = 5, measureNatural = 0, gridFit = 2, grayscale = 1;
                var create = (delegate* unmanaged[Stdcall]<nint, GlyphRun*, nint, int, int, int, int, float, float, nint*, int>)Slot(_factory, 30);
                if (create(_factory, &run, 0, symmetric ? naturalSymmetric : natural, measureNatural, gridFit,
                    grayscale, 0, 0, &analysis) < 0 || analysis == 0) return false;
                return TryReadAlphaTexture(analysis, out mask);
            }
            finally { Release(analysis); }
        }

        private static bool TryReadAlphaTexture(nint analysis, [NotNullWhen(true)] out WindowsGlyphMask? mask)
        {
            mask = null;
            // Grayscale uses DirectWrite's one-byte texture format.
            const int oneByteTexture = 0, maximumMaskEdge = 128;
            var bounds = new MaskBounds();
            var getBounds = (delegate* unmanaged[Stdcall]<nint, int, MaskBounds*, int>)Slot(analysis, 3);
            if (getBounds(analysis, oneByteTexture, &bounds) < 0) return false;
            long width = (long)bounds.Right - bounds.Left, height = (long)bounds.Bottom - bounds.Top;
            if (width <= 0 || height <= 0)
            {
                mask = new(0, 0, 0, 0, []);
                return true;
            }
            if (width > maximumMaskEdge || height > maximumMaskEdge ||
                bounds.Left is < -128 or > 128 || bounds.Top is < -128 or > 128) return false;
            var alpha = new byte[(int)(width * height)];
            var getTexture = (delegate* unmanaged[Stdcall]<nint, int, MaskBounds*, byte*, uint, int>)Slot(analysis, 4);
            fixed (byte* data = alpha)
                if (getTexture(analysis, oneByteTexture, &bounds, data, (uint)alpha.Length) < 0) return false;
            mask = new(bounds.Left, bounds.Top, (int)width, (int)height, alpha);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct MaskBounds(int Left, int Top, int Right, int Bottom);
}
