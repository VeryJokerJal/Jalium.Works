using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static TextPictureContour? CreateWordPictureContour(TextPicture picture, RasterAsset? asset)
    {
        const int longestSide = 64;
        double scale = longestSide / Math.Max(picture.Width, picture.Height);
        int width = Math.Max(1, (int)Math.Round(picture.Width * scale));
        int height = Math.Max(1, (int)Math.Round(picture.Height * scale));
        bool[] mask;
        if (picture.Svg is { } svg && RenderSvgPixels(svg.Drawing, width, height, picture.Crop) is { } pixels)
        {
            mask = new bool[width * height];
            for (int i = 0; i < mask.Length; i++) mask[i] = pixels[i * 4 + 3] >= 32;
        }
        else if (asset?.Format == RasterFormat.Png)
        {
            try
            {
                if (RasterAssetDecoder.Decode(asset) is not { HasAlpha: true } decoded) return null;
                var crop = picture.Crop;
                int left = (int)Math.Floor(decoded.Width * (crop?.Left ?? 0));
                int top = (int)Math.Floor(decoded.Height * (crop?.Top ?? 0));
                int right = (int)Math.Ceiling(decoded.Width * (1 - (crop?.Right ?? 0)));
                int bottom = (int)Math.Ceiling(decoded.Height * (1 - (crop?.Bottom ?? 0)));
                width = Math.Min(width, right - left);
                height = Math.Min(height, bottom - top);
                mask = new bool[width * height];
                for (int y = top; y < bottom; y++)
                {
                    int row = (y - top) * height / (bottom - top) * width;
                    for (int x = left; x < right; x++)
                        if (decoded.Pixels[(y * decoded.Width + x) * 4 + 3] >= 32)
                            mask[row + (x - left) * width / (right - left)] = true;
                }
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException) { return null; }
        }
        else return null;

        if (mask.All(value => value)) return null;
        return TracePictureContour(mask, width, height);
    }

    private static TextPictureContour? TracePictureContour(bool[] mask, int width, int height)
    {
        int stride = width + 1;
        var directions = new byte[(height + 1) * stride];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (!Filled(x, y)) continue;
                int vertex = y * stride + x;
                if (!Filled(x, y - 1)) directions[vertex] |= 1;
                if (!Filled(x + 1, y)) directions[vertex + 1] |= 2;
                if (!Filled(x, y + 1)) directions[vertex + stride + 1] |= 4;
                if (!Filled(x - 1, y)) directions[vertex + stride] |= 8;
            }

        int[] offset = [1, stride, -1, -stride];
        var commands = new List<FixedPathSegment>();
        for (int start = 0; start < directions.Length; start++)
            while (directions[start] != 0)
            {
                int current = start;
                int direction = BitOperations.TrailingZeroCount(directions[start]);
                commands.Add(new(FixedPathVerb.Move, Point(start)));
                while (true)
                {
                    directions[current] &= (byte)~(1 << direction);
                    current += offset[direction];
                    if (current == start) break;
                    // Following the right-hand edge keeps diagonal cells in separate closed paths.
                    if (directions[current] == 0) return null;
                    int next = (direction + 1) & 3;
                    while ((directions[current] & (1 << next)) == 0) next = (next + 3) & 3;
                    if (direction != next) commands.Add(new(FixedPathVerb.Line, Point(current)));
                    direction = next;
                }
                commands.Add(new(FixedPathVerb.Close, default));
                if (commands.Count >= TextPictureContour.MaximumSegments) return null;
            }

        if (commands.Count == 0)
            return new("M 0 0 L 0 0 L 0 0 Z", Edited: false);
        const float extent = TextPictureContour.CoordinateSize;
        return TextPictureContour.FromDrawingPath(commands, Matrix3x2.CreateScale(extent / width, extent / height), edited: false);

        bool Filled(int x, int y) => x >= 0 && x < width && y >= 0 && y < height && mask[y * width + x];
        Vector2 Point(int vertex) => new(vertex % stride, vertex / stride);
    }
}
