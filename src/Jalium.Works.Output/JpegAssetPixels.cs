namespace Jalium.Works.Output;

internal static partial class RasterAssetDecoder
{
    private static void PutJpegBlock(JpegComponent component, int column, int row, ReadOnlySpan<short> block)
    {
        if (column * 8 >= component.Width || row * 8 >= component.Height) return;
        var quantizer = component.Quantizer!;
        var plane = component.Plane!;
        int stride = component.StrideBlocks * 8, origin = row * 8 * stride + column * 8;
        if (block[1..].IndexOfAnyExcept((short)0) < 0)
        {
            byte sample = JpegSample(block[0] * quantizer[0] / 8f + 128);
            for (int y = 0; y < 8; y++) plane.AsSpan(origin + y * stride, 8).Fill(sample);
            return;
        }
        Span<float> horizontal = stackalloc float[64], coefficients = stackalloc float[8];
        for (int v = 0; v < 8; v++)
        {
            int start = v * 8;
            var input = block.Slice(start, 8);
            var result = horizontal.Slice(start, 8);
            if (input[1..].IndexOfAnyExcept((short)0) < 0)
            {
                result.Fill(input[0] * quantizer[start] * JpegBasis[0]);
                continue;
            }
            for (int u = 0; u < 8; u++) coefficients[u] = input[u] * quantizer[start + u];
            for (int x = 0; x < 8; x++)
            {
                float sum = 0;
                for (int u = 0; u < 8; u++) sum += coefficients[u] * JpegBasis[x * 8 + u];
                result[x] = sum;
            }
        }
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 8; x++)
        {
            float sum = 128;
            for (int v = 0; v < 8; v++) sum += horizontal[v * 8 + x] * JpegBasis[y * 8 + v];
            plane[origin + y * stride + x] = JpegSample(sum);
        }
    }

    private static float[] BuildJpegBasis()
    {
        var basis = new float[64];
        for (int position = 0; position < 8; position++)
        for (int frequency = 0; frequency < 8; frequency++)
            basis[position * 8 + frequency] = (float)(Math.Cos((2 * position + 1) * frequency * Math.PI / 16) *
                (frequency == 0 ? Math.Sqrt(0.125) : 0.5));
        return basis;
    }

    private static byte JpegSample(float value) => (byte)Math.Clamp((int)MathF.Floor(value + 0.5f), 0, 255);

    private static (int R, int G, int B) ConvertYCbCr(int y, int cb, int cr)
    {
        cb -= 128; cr -= 128;
        return (
            Math.Clamp(y + ((91881 * cr + 32768) >> 16), 0, 255),
            Math.Clamp(y - ((22554 * cb + 46802 * cr + 32768) >> 16), 0, 255),
            Math.Clamp(y + ((116130 * cb + 32768) >> 16), 0, 255));
    }

    private sealed class JpegSampler
    {
        private readonly byte[] _plane;
        private readonly int _stride;
        private readonly JpegAxisSample[]? _columns, _rows;

        internal JpegSampler(JpegComponent component, int width, int height, int maxH, int maxV)
        {
            _plane = component.Plane!;
            _stride = component.StrideBlocks * 8;
            // A subpixel plane narrower than three samples has no interior for a horizontal interpolation kernel.
            bool box = component.H * 2 == maxH && component.Width <= 2;
            _columns = component.H == maxH ? null : BuildAxis(width, component.Width, component.H, maxH, box);
            _rows = component.V == maxV ? null : BuildAxis(height, component.Height, component.V, maxV, box);
        }

        internal int Sample(int x, int y)
        {
            if (_columns is null && _rows is null) return _plane[y * _stride + x];
            var column = _columns is null ? new JpegAxisSample(x, x, 0) : _columns[x];
            var row = _rows is null ? new JpegAxisSample(y, y, 0) : _rows[y];
            int top = _plane[row.Lower * _stride + column.Lower] * (256 - column.Weight) + _plane[row.Lower * _stride + column.Upper] * column.Weight;
            int bottom = _plane[row.Upper * _stride + column.Lower] * (256 - column.Weight) + _plane[row.Upper * _stride + column.Upper] * column.Weight;
            return (top * (256 - row.Weight) + bottom * row.Weight + 32768) >> 16;
        }

        private static JpegAxisSample[] BuildAxis(int outputLength, int sourceLength, int factor, int maxFactor, bool box)
        {
            var axis = new JpegAxisSample[outputLength];
            int divisor = 2 * maxFactor;
            for (int index = 0; index < axis.Length; index++)
            {
                if (box)
                {
                    int nearest = Math.Min(index * factor / maxFactor, sourceLength - 1);
                    axis[index] = new(nearest, nearest, 0);
                    continue;
                }
                int numerator = Math.Clamp((2 * index + 1) * factor - maxFactor, 0, (sourceLength - 1) * divisor);
                int lower = numerator / divisor;
                axis[index] = new(lower, Math.Min(lower + 1, sourceLength - 1), (numerator % divisor) * 256 / divisor);
            }
            return axis;
        }
    }

    private readonly record struct JpegAxisSample(int Lower, int Upper, int Weight);
}
