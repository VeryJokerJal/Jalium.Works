using System.IO.Compression;

namespace Jalium.Works.Output;

internal static partial class PngPageWriter
{
    internal static byte[]? EncodeCompactPicture(DecodedRaster image, int byteLimit, CancellationToken token)
    {
        int channels = image.HasAlpha ? 4 : 3;
        int length = checked(image.Width * channels);
        byte[] previous = new byte[length], row = new byte[length];
        byte[] best = new byte[length + 1], candidate = new byte[length + 1];
        using var output = new MemoryStream();
        output.Write(Signature);
        var header = Header(image.Width, image.Height);
        header[9] = image.HasAlpha ? (byte)6 : (byte)2;
        WriteChunkAsync(output, HeaderTag, header, token).GetAwaiter().GetResult();
        WriteChunkAsync(output, ColorTag, new byte[] { 0 }, token).GetAwaiter().GetResult();
        using var chunks = new ImageDataStream(output, token);
        using (var zlib = new ZLibStream(chunks, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            for (int y = 0; y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                var rgba = image.Pixels.AsSpan(y * image.Width * 4, image.Width * 4);
                if (channels == 4) rgba.CopyTo(row);
                else
                    for (int x = 0; x < image.Width; x++) rgba.Slice(x * 4, 3).CopyTo(row.AsSpan(x * 3, 3));

                int bestCost = int.MaxValue;
                for (byte filter = 0; filter <= 4; filter++)
                {
                    candidate[0] = filter;
                    int cost = FilterRow(row, previous, channels, filter, candidate.AsSpan(1));
                    if (cost >= bestCost) continue;
                    bestCost = cost;
                    (best, candidate) = (candidate, best);
                }
                zlib.Write(best);
                if (output.Length > byteLimit) return null;
                (row, previous) = (previous, row);
            }
        }
        WriteChunkAsync(output, EndTag, ReadOnlyMemory<byte>.Empty, token).GetAwaiter().GetResult();
        return output.Length <= byteLimit ? output.ToArray() : null;
    }

    private static int FilterRow(ReadOnlySpan<byte> row, ReadOnlySpan<byte> previous, int channels, byte filter, Span<byte> output)
    {
        int score = 0;
        for (int index = 0; index < row.Length; index++)
        {
            int left = index >= channels ? row[index - channels] : 0;
            int up = previous[index];
            int estimate = filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                _ => RasterAssetDecoder.Paeth(left, up, index >= channels ? previous[index - channels] : 0)
            };
            byte amount = unchecked((byte)(row[index] - estimate));
            output[index] = amount;
            score += Math.Abs((int)unchecked((sbyte)amount));
        }
        return score;
    }
}
