using System.Buffers.Binary;
using System.IO.Compression;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class NativeRasterDecoderTests
{
    internal const string ProgressiveRgb =
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAMCAgMCAgMDAgMDAwMDBAcFBAQEBAkGBwUHCgkLCwoJCgoMDREODAwQDAoKDhQPEBES" +
        "ExMTCw4UFhQSFhESExL/2wBDAQMDAwQEBAgFBQgSDAoMEhISEhISEhISEhISEhISEhISEhISEhISEhISEhISEhISEhISEhISEhIS" +
        "EhISEhISEhL/wgARCAALAAkDAREAAhEBAxEB/8QAFAABAAAAAAAAAAAAAAAAAAAABv/EABcBAAMBAAAAAAAAAAAAAAAAAAMFBgf/" +
        "2gAMAwEAAhADEAAAARBSKmNm1RYSqY2f/8QAGRAAAwADAAAAAAAAAAAAAAAAAAIFAxMV/9oACAEBAAEFAp8U4pPxIakP/8QAHREA" +
        "AQMFAQAAAAAAAAAAAAAAAAIFIQMTFTFRYf/aAAgBAwEBPwFledSZn0Zaq4kur6f/xAAZEQEAAgMAAAAAAAAAAAAAAAAAAQQDERP/" +
        "2gAIAQIBAT8Br5HRXlt//8QAGRAAAgMBAAAAAAAAAAAAAAAAAAEhIjEy/9oACAEBAAY/AlBgqo5R/8QAFRABAQAAAAAAAAAAAAAA" +
        "AAAAIPH/2gAIAQEAAT8hijQj/9oADAMBAAIAAwAAABAkD//EABYRAAMAAAAAAAAAAAAAAAAAAAAQYf/aAAgBAwEBPxBgMuP/xAAZ" +
        "EQABBQAAAAAAAAAAAAAAAAAAARARITH/2gAIAQIBAT8QzatRI//EABoQAAICAwAAAAAAAAAAAAAAAAAREEFhofD/2gAIAQEAAT8Q" +
        "0Y5QtiVEf//Z";
    private const string AdobeCmyk =
        "/9j/7gAOQWRvYmUAZAAAAAAA/9sAQwADAgIDAgIDAwMDBAMDBAUIBQUEBAUKBwcGCAwKDAwLCgsLDQ4SEA0OEQ4LCxAWEBETFBUV" +
        "FQwPFxgWFBgSFBUU/8AAFAgACAAIBEMRAE0RAFkRAEsRAP/EABUAAQEAAAAAAAAAAAAAAAAAAAgH/8QAFBABAAAAAAAAAAAAAAAA" +
        "AAAAAP/aAA4EQwBNAFkASwAAPwB6kGaayv/Z";

    [Fact]
    public void ReconstructsAllPngRowFiltersAndMultipleIdatChunks()
    {
        using var scan = new MemoryStream();
        var expected = new List<byte>();
        byte[] previous = new byte[9];
        for (int filter = 0; filter <= 4; filter++)
        {
            byte[] row = Enumerable.Range(0, 9).Select(index => (byte)(filter * 29 + index * 19)).ToArray();
            scan.WriteByte((byte)filter);
            for (int index = 0; index < row.Length; index++)
            {
                int left = index < 3 ? 0 : row[index - 3], up = previous[index], diagonal = index < 3 ? 0 : previous[index - 3];
                int predicted = filter switch
                {
                    1 => left, 2 => up, 3 => (left + up) / 2,
                    4 => new[] { left, up, diagonal }.OrderBy(candidate => Math.Abs(left + up - diagonal - candidate)).First(),
                    _ => 0
                };
                scan.WriteByte(unchecked((byte)(row[index] - predicted)));
                expected.Add(row[index]);
                if (index % 3 == 2) expected.Add(255);
            }
            previous = row;
        }
        var result = Decode(Png(3, 5, 8, 2, 0, scan.ToArray()));
        Assert.Equal((3, 5, false), (result.Width, result.Height, result.HasAlpha));
        Assert.Equal(expected, result.Pixels);
    }

    [Fact]
    public void HandlesAdam7IndexedTransparencyAndSixteenBitSamples()
    {
        using var interlaced = new MemoryStream();
        foreach (var (x, y, dx, dy) in new[] { (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4),
                     (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2) })
            for (int row = y; row < 5; row += dy)
            {
                interlaced.WriteByte(0);
                for (int column = x; column < 7; column += dx)
                    interlaced.Write(AdamPixel(column, row));
            }
        var result = Decode(Png(7, 5, 8, 6, 1, interlaced.ToArray()));
        Assert.True(result.HasAlpha);
        Assert.Equal(Enumerable.Range(0, 35).SelectMany(index => AdamPixel(index % 7, index / 7)), result.Pixels);

        var palette = Decode(Png(4, 1, 2, 3, 0, [0, 0b00011011],
            ("PLTE", [10, 20, 30, 50, 60, 70, 100, 110, 120, 220, 230, 240]), ("tRNS", [0, 127])));
        Assert.Equal(new byte[] { 10, 20, 30, 0, 50, 60, 70, 127, 100, 110, 120, 255, 220, 230, 240, 255 }, palette.Pixels);
        Assert.True(palette.HasAlpha);

        var deep = Decode(Png(2, 1, 16, 4, 0, [3, 0x80, 0x00, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00]));
        // The test scan uses Average with four-byte pixels; the second pixel receives half of each left channel.
        Assert.Equal(new byte[] { 128, 128, 128, 255, 64, 64, 64, 127 }, deep.Pixels);

        static byte[] AdamPixel(int x, int y) => [(byte)(31 * x), (byte)(49 * y), (byte)(20 * (x + y)), (byte)(21 * (x + y))];
    }

    [Fact]
    public void RejectsPngOverflowCrcAndLengthMismatchAndIdentifiesColorProfileDeclarations()
    {
        var standard = RasterAsset.Read(Png(1, 1, 8, 0, 0, [0, 20], ("gAMA", [0, 0, 0xb1, 0x8f])));
        Assert.True(RasterAssetDecoder.CanDecodePngAsSrgb(standard));
        var profiled = RasterAsset.Read(Png(1, 1, 8, 0, 0, [0, 20], ("gAMA", [0, 1, 0x86, 0xa0])));
        Assert.False(RasterAssetDecoder.CanDecodePngAsSrgb(profiled));
        var tag = RasterAsset.Read(Png(1, 1, 8, 0, 0, [0, 20], ("cICP", [9, 16, 0, 1])));
        Assert.False(RasterAssetDecoder.CanDecodePngAsSrgb(tag));
        var corrupted = standard.Bytes.ToArray();
        corrupted[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => Decode(corrupted));
        Assert.Throws<InvalidDataException>(() => Decode(Png(1, 1, 8, 0, 0, [0, 20, 30])));
        Assert.Throws<InvalidDataException>(() => Decode(Png(1, 1, 8, 0, 0, [0])));
        Assert.Throws<InvalidDataException>(() => RasterAssetDecoder.Decode(standard with { PixelWidth = int.MaxValue }));
        Assert.Throws<InvalidDataException>(() => RasterAssetDecoder.Decode(standard with { PixelWidth = 2 }));
    }

    [Fact]
    public void DecodesSequentialGrayscaleMcusWithRestartAndRejectsTruncation()
    {
        using var bytes = new MemoryStream();
        bytes.Write([0xff, 0xd8]);
        JpegSegment(bytes, 0xdb, [0, .. Enumerable.Repeat((byte)1, 64)]);
        JpegSegment(bytes, 0xc0, [8, 0, 8, 0, 16, 1, 1, 0x11, 0]);
        JpegSegment(bytes, 0xc4, [0, 1, .. new byte[15], 0, 0x10, 1, .. new byte[15], 0]);
        JpegSegment(bytes, 0xdd, [0, 1]);
        JpegSegment(bytes, 0xda, [1, 1, 0, 0, 63, 0]);
        bytes.Write([0x3f, 0xff, 0xd0, 0x3f, 0xff, 0xd9]);
        var jpeg = bytes.ToArray();
        var result = Decode(jpeg);
        Assert.Equal((16, 8, false), (result.Width, result.Height, result.HasAlpha));
        for (int offset = 0; offset < result.Pixels.Length; offset += 4)
            Assert.Equal(new byte[] { 128, 128, 128, 255 }, result.Pixels.AsSpan(offset, 4).ToArray());
        Assert.Throws<InvalidDataException>(() => Decode(jpeg[..^3]));
        jpeg[^4] = 0xd1;
        Assert.Throws<InvalidDataException>(() => Decode(jpeg));
    }

    [Fact]
    public void DecodesProgressiveRefinementsAndAdobeCmykAndYcck()
    {
        var progressive = Decode(Convert.FromBase64String(ProgressiveRgb));
        Assert.Equal((9, 11, false), (progressive.Width, progressive.Height, progressive.HasAlpha));
        PixelNear(progressive, 0, 0, [24, 20, 17, 255]);
        PixelNear(progressive, 7, 1, [159, 38, 115, 255]);
        PixelNear(progressive, 4, 6, [100, 130, 122, 255]);
        PixelNear(progressive, 8, 10, [175, 200, 207, 255]);
        var cmyk = Convert.FromBase64String(AdobeCmyk);
        PixelNear(Decode(cmyk), 0, 0, [143, 115, 135, 255]);
        cmyk[cmyk.AsSpan().IndexOf("Adobe"u8) + 11] = 2;
        PixelNear(Decode(cmyk), 0, 0, [0, 70, 0, 255]);
    }

    [Fact]
    public void ColorGateLimitsJpegNativeRoutingToUnprofiledColorImages()
    {
        var jpeg = Convert.FromBase64String(ProgressiveRgb);
        Assert.True(RasterAssetDecoder.TryGetJpegColorTransform(RasterAsset.Read(jpeg), out int transform));
        Assert.Equal(1, transform);
        Assert.False(RasterAssetDecoder.TryGetJpegColorTransform(RasterAsset.Read(Convert.FromBase64String(AdobeCmyk)), out _));
        using var profiled = new MemoryStream();
        profiled.Write(jpeg.AsSpan(0, 2));
        JpegSegment(profiled, 0xe2, [.. "ICC_PROFILE\0"u8, 1, 1, 0]);
        profiled.Write(jpeg.AsSpan(2));
        Assert.False(RasterAssetDecoder.TryGetJpegColorTransform(RasterAsset.Read(profiled.ToArray()), out _));
    }

    private static void PixelNear(DecodedRaster raster, int x, int y, byte[] expected)
    {
        int from = (y * raster.Width + x) * 4;
        for (int channel = 0; channel < 4; channel++)
            Assert.InRange(Math.Abs(expected[channel] - raster.Pixels[from + channel]), 0, 3);
    }

    private static DecodedRaster Decode(byte[] bytes) => RasterAssetDecoder.Decode(RasterAsset.Read(bytes));

    private static byte[] Png(int width, int height, byte depth, byte color, byte interlace, byte[] data,
        params (string Type, byte[] Content)[] metadata)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = depth;
        header[9] = color;
        header[12] = interlace;
        PngChunk(output, "IHDR", header);
        foreach (var item in metadata) PngChunk(output, item.Type, item.Content);
        using var compressed = new MemoryStream();
        using (var encoder = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) encoder.Write(data);
        byte[] zipped = compressed.ToArray();
        PngChunk(output, "IDAT", zipped.AsSpan(0, zipped.Length / 2));
        PngChunk(output, "IDAT", zipped.AsSpan(zipped.Length / 2));
        PngChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void PngChunk(Stream output, string name, ReadOnlySpan<byte> data)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(field, data.Length);
        output.Write(field);
        byte[] kind = System.Text.Encoding.ASCII.GetBytes(name);
        output.Write(kind);
        output.Write(data);
        uint crc = uint.MaxValue;
        foreach (byte item in kind.Concat(data.ToArray()))
        {
            crc ^= item;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(field, ~crc);
        output.Write(field);
    }

    private static void JpegSegment(Stream output, byte marker, byte[] body)
    {
        output.Write([0xff, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2)]);
        output.Write(body);
    }
}
