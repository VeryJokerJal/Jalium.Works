using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal sealed class PresentationPrintColorConversion(PresentationPrintColor mode, CancellationToken token)
{
    private readonly ConditionalWeakTable<DecodedRaster, DecodedRaster> _images = new();

    internal bool IsBinary => mode == PresentationPrintColor.BlackAndWhite;

    internal uint Ink(uint color)
    {
        uint gray = FixedPageColor.Grayscale(color);
        if (!IsBinary) return gray;
        if (Opacity((byte)(gray >> 24)) == 0) return FixedPageColor.Transparent;
        return (byte)gray < 128 ? FixedPageColor.Black : FixedPageColor.White;
    }

    internal byte Opacity(byte opacity) => IsBinary ? (byte)(opacity < 128 ? 0 : 255) : opacity;

    internal uint? Ink(uint? color) => color is { } value ? Ink(value) : null;
    internal SlideSvgStroke? Stroke(SlideSvgStroke? stroke) => stroke is { } line ? line with { Argb = Ink(line.Argb) } : null;

    internal GraphicsSlidePath[] Paths(GraphicsSlidePath[] paths) => Array.ConvertAll(paths, path => path with
    {
        Fill = Ink(path.Fill),
        Stroke = Stroke(path.Stroke)
    });

    internal DecodedRaster Image(DecodedRaster image) => _images.GetValue(image, ConvertImage);

    private DecodedRaster ConvertImage(DecodedRaster image)
    {
        var converted = new byte[image.Pixels.Length];
        var pixels = image.Pixels;
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            if ((offset & 0xffff) == 0) token.ThrowIfCancellationRequested();
            uint ink = Ink(FixedPageColor.Rgb(pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]));
            converted[offset] = converted[offset + 1] = converted[offset + 2] = (byte)ink;
            converted[offset + 3] = (byte)(ink >> 24);
        }
        return image with { Pixels = converted };
    }

    internal static void QuantizeRgba(Span<byte> pixels)
    {
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            byte alpha = pixels[offset + 3] < 128 ? (byte)0 : (byte)255;
            byte level = alpha == 0 || pixels[offset] < 128 ? (byte)0 : (byte)255;
            pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = level;
            pixels[offset + 3] = alpha;
        }
    }
}
