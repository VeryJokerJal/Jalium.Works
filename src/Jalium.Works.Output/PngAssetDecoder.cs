using System.Buffers.Binary;
using System.IO.Compression;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal static partial class RasterAssetDecoder
{
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] PngCrcTable = CreatePngCrcTable();
    private static readonly PngPass[] Adam7 =
    [
        new(0, 0, 8, 8), new(4, 0, 8, 8), new(0, 4, 4, 8), new(2, 0, 4, 4),
        new(0, 2, 2, 4), new(1, 0, 2, 2), new(0, 1, 1, 2)
    ];

    /// <summary>Checks declarations before the pixel data so a caller can retain non-sRGB color management.</summary>
    internal static bool CanDecodePngAsSrgb(RasterAsset asset, bool forCompression = false)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var bytes = asset.Bytes.AsSpan();
        if (asset.Format != RasterFormat.Png || bytes.Length is < 33 or > MaximumEncodedBytes || !bytes.StartsWith(PngSignature))
            return false;
        var input = bytes[PngSignature.Length..];
        try
        {
            if (CheckPngChunk(input) != 13 || !input.Slice(4, 4).SequenceEqual("IHDR"u8)) return false;
            input = input[25..];
            while (!input.IsEmpty)
            {
                int length = CheckPngChunk(input);
                var type = input.Slice(4, 4);
                if (type.SequenceEqual("IDAT"u8)) return true;
                var payload = input.Slice(8, length);
                if (type.SequenceEqual("iCCP"u8) || type.SequenceEqual("IEND"u8) ||
                    forCompression && (type.SequenceEqual("acTL"u8) || type.SequenceEqual("eXIf"u8)) ||
                    type.SequenceEqual("gAMA"u8) && (length != 4 || BinaryPrimitives.ReadUInt32BigEndian(payload) != 45455) ||
                    type.SequenceEqual("cHRM"u8) && !StandardPngChromaticity(payload) ||
                    type.SequenceEqual("cICP"u8) && !payload.SequenceEqual(new byte[] { 1, 13, 0, 1 }) ||
                    type.SequenceEqual("sRGB"u8) && (length != 1 || payload[0] > 3))
                    return false;
                input = input[(length + 12)..];
            }
        }
        catch (InvalidDataException) { }
        return false;
    }

    private static bool StandardPngChromaticity(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<uint> coordinates = [31270, 32900, 64000, 33000, 30000, 60000, 15000, 6000];
        if (data.Length != coordinates.Length * 4) return false;
        for (int index = 0; index < coordinates.Length; index++)
            if (BinaryPrimitives.ReadUInt32BigEndian(data[(index * 4)..]) != coordinates[index]) return false;
        return true;
    }

    private static DecodedRaster DecodePng(ReadOnlySpan<byte> bytes, int expectedWidth, int expectedHeight)
    {
        if (bytes.Length < 33 || !bytes.StartsWith(PngSignature))
            throw new InvalidDataException("PNG 文件签名无效。");
        var input = bytes[PngSignature.Length..];
        int headerLength = CheckPngChunk(input);
        if (!input.Slice(4, 4).SequenceEqual("IHDR"u8) || headerLength != 13)
            throw new InvalidDataException("PNG 图片头无效。");
        var header = input.Slice(8, headerLength);
        input = input[(headerLength + 12)..];

        int width = BinaryPrimitives.ReadInt32BigEndian(header), height = BinaryPrimitives.ReadInt32BigEndian(header[4..]);
        EnsureDimensions(width, height);
        if (width != expectedWidth || height != expectedHeight)
            throw new InvalidDataException("PNG 实际尺寸与图片资源记录不符。");
        int depth = header[8], color = header[9], interlace = header[12];
        int channels = color switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0 || header[10] != 0 || header[11] != 0 || interlace is not (0 or 1) ||
            depth is not (1 or 2 or 4 or 8 or 16) || depth < 8 && color is not (0 or 3) || color == 3 && depth == 16)
            throw new InvalidDataException("PNG 位深、颜色类型或扫描方法无效。");

        using var compressed = new MemoryStream();
        ReadOnlySpan<byte> palette = [], transparency = [];
        bool hasData = false, dataEnded = false, ended = false;
        while (!input.IsEmpty)
        {
            int length = CheckPngChunk(input);
            var type = input.Slice(4, 4);
            var data = input.Slice(8, length);
            input = input[(length + 12)..];
            if (type.SequenceEqual("IDAT"u8))
            {
                if (dataEnded || color == 3 && palette.IsEmpty)
                    throw new InvalidDataException("PNG 的像素数据块位置无效。");
                hasData = true;
                compressed.Write(data);
                continue;
            }
            dataEnded |= hasData;
            if (type.SequenceEqual("IEND"u8))
            {
                if (!data.IsEmpty || compressed.Length == 0 || !input.IsEmpty)
                    throw new InvalidDataException("PNG 结束块或压缩数据长度无效。");
                ended = true;
                break;
            }
            if (type.SequenceEqual("PLTE"u8))
            {
                if (!palette.IsEmpty || !transparency.IsEmpty || hasData || color is 0 or 4 || data.IsEmpty ||
                    data.Length > 768 || data.Length % 3 != 0 || color == 3 && data.Length / 3 > 1 << depth)
                    throw new InvalidDataException("PNG 调色板无效。");
                palette = data;
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (!transparency.IsEmpty || hasData || !ValidPngTransparency(data, palette, color, depth))
                    throw new InvalidDataException("PNG 透明色表无效。");
                transparency = data;
            }
            else if ((type[0] & 0x20) == 0)
                throw new NotSupportedException("PNG 含有不支持的关键数据块。");
        }
        if (!ended) throw new InvalidDataException("PNG 缺少结束块。");

        compressed.Position = 0;
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress, leaveOpen: true);
        byte[] pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        var scan = new PngPixels(width, height, color, depth, channels, palette, transparency, pixels);
        try
        {
            if (interlace == 0) scan.Read(zlib, new(0, 0, 1, 1));
            else foreach (var pass in Adam7) scan.Read(zlib, pass);
            if (zlib.ReadByte() != -1) throw new InvalidDataException("PNG 解压后的数据超出声明尺寸。");
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("PNG 压缩像素数据不完整。", error);
        }
        return new(width, height, pixels, scan.HasAlpha);
    }

    private static int CheckPngChunk(ReadOnlySpan<byte> input)
    {
        if (input.Length < 12) throw new InvalidDataException("PNG 数据块不完整。");
        uint length = BinaryPrimitives.ReadUInt32BigEndian(input);
        if (length > (uint)(input.Length - 12)) throw new InvalidDataException("PNG 数据块长度无效。");
        int count = (int)length;
        var type = input.Slice(4, 4);
        if (!char.IsAsciiLetter((char)type[0]) || !char.IsAsciiLetter((char)type[1]) ||
            !char.IsAsciiLetterUpper((char)type[2]) || !char.IsAsciiLetter((char)type[3]))
            throw new InvalidDataException("PNG 数据块类型无效。");
        uint crc = uint.MaxValue;
        foreach (byte item in input.Slice(4, count + 4)) crc = PngCrcTable[(byte)(crc ^ item)] ^ (crc >> 8);
        if (~crc != BinaryPrimitives.ReadUInt32BigEndian(input[(count + 8)..]))
            throw new InvalidDataException("PNG 数据块 CRC 校验失败。");
        return count;
    }

    private static uint[] CreatePngCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint entry = index;
            for (int bit = 0; bit < 8; bit++) entry = (entry & 1) == 0 ? entry >> 1 : 0xEDB88320u ^ (entry >> 1);
            table[index] = entry;
        }
        return table;
    }

    private static bool ValidPngTransparency(ReadOnlySpan<byte> data, ReadOnlySpan<byte> palette, int color, int depth)
    {
        int limit = 1 << depth;
        return color switch
        {
            0 => data.Length == 2 && BinaryPrimitives.ReadUInt16BigEndian(data) < limit,
            2 => data.Length == 6 && BinaryPrimitives.ReadUInt16BigEndian(data) < limit &&
                BinaryPrimitives.ReadUInt16BigEndian(data[2..]) < limit && BinaryPrimitives.ReadUInt16BigEndian(data[4..]) < limit,
            3 => !data.IsEmpty && data.Length <= palette.Length / 3,
            _ => false
        };
    }

    private readonly record struct PngPass(int X, int Y, int StepX, int StepY);

    private ref struct PngPixels(int width, int height, int color, int depth, int channels,
        ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency, Span<byte> pixels)
    {
        private readonly ReadOnlySpan<byte> _palette = palette;
        private readonly ReadOnlySpan<byte> _transparent = transparency;
        private readonly Span<byte> _pixels = pixels;

        internal bool HasAlpha { get; private set; }

        internal void Read(Stream source, PngPass pass)
        {
            if (pass.X >= width || pass.Y >= height) return;
            int columns = (width - pass.X + pass.StepX - 1) / pass.StepX;
            int length = (columns * depth * channels + 7) / 8;
            int pixelBytes = (channels * depth + 7) / 8;
            byte[] previous = pass.Y + pass.StepY < height ? new byte[length] : [];
            byte[] current = new byte[length];
            for (int row = pass.Y; row < height; row += pass.StepY)
            {
                int filter = source.ReadByte();
                if (filter < 0) throw new EndOfStreamException();
                source.ReadExactly(current);
                Unfilter(current, previous, pixelBytes, filter);
                int offset = (row * width + pass.X) * 4;
                for (int column = 0; column < columns; column++, offset += pass.StepX * 4)
                    PutPixel(current, column * channels, _pixels.Slice(offset, 4));
                (previous, current) = (current, previous);
            }
        }

        private void PutPixel(ReadOnlySpan<byte> row, int index, Span<byte> output)
        {
            int first = Sample(row, index);
            byte alpha = 255;
            if (color == 3)
            {
                if (first >= _palette.Length / 3) throw new InvalidDataException("PNG 像素引用了不存在的调色板颜色。");
                _palette.Slice(first * 3, 3).CopyTo(output);
                if (first < _transparent.Length) alpha = _transparent[first];
            }
            else if (color is 0 or 4)
            {
                output[0] = output[1] = output[2] = Scale(first);
                if (color == 4) alpha = Scale(Sample(row, index + 1));
                else if (!_transparent.IsEmpty && first == BinaryPrimitives.ReadUInt16BigEndian(_transparent)) alpha = 0;
            }
            else
            {
                int green = Sample(row, index + 1), blue = Sample(row, index + 2);
                output[0] = Scale(first);
                output[1] = Scale(green);
                output[2] = Scale(blue);
                if (color == 6) alpha = Scale(Sample(row, index + 3));
                else if (!_transparent.IsEmpty && first == BinaryPrimitives.ReadUInt16BigEndian(_transparent) &&
                    green == BinaryPrimitives.ReadUInt16BigEndian(_transparent[2..]) && blue == BinaryPrimitives.ReadUInt16BigEndian(_transparent[4..]))
                    alpha = 0;
            }
            output[3] = alpha;
            HasAlpha |= alpha != 255;
        }

        private int Sample(ReadOnlySpan<byte> row, int index)
        {
            if (depth == 8) return row[index];
            if (depth == 16) return BinaryPrimitives.ReadUInt16BigEndian(row[(index * 2)..]);
            int bit = index * depth;
            return (row[bit >> 3] >> (8 - depth - (bit & 7))) & ((1 << depth) - 1);
        }

        private byte Scale(int sample)
        {
            if (depth == 8) return (byte)sample;
            int top = (1 << depth) - 1;
            return (byte)((sample * 255 + top / 2) / top);
        }
    }

    private static void Unfilter(Span<byte> row, ReadOnlySpan<byte> previous, int stride, int filter)
    {
        switch (filter)
        {
            case 0: return;
            case 1:
                for (int index = stride; index < row.Length; index++) row[index] = unchecked((byte)(row[index] + row[index - stride]));
                return;
            case 2:
                if (previous.IsEmpty) return;
                for (int index = 0; index < row.Length; index++) row[index] = unchecked((byte)(row[index] + previous[index]));
                return;
            case 3:
                for (int index = 0; index < row.Length; index++)
                    row[index] = unchecked((byte)(row[index] + (((previous.IsEmpty ? 0 : previous[index]) +
                        (index >= stride ? row[index - stride] : 0)) >> 1)));
                return;
            case 4:
                for (int index = 0; index < row.Length; index++)
                    row[index] = unchecked((byte)(row[index] + (previous.IsEmpty
                        ? index >= stride ? row[index - stride] : 0
                        : Paeth(index >= stride ? row[index - stride] : 0, previous[index], index >= stride ? previous[index - stride] : 0))));
                return;
            default: throw new InvalidDataException("PNG 扫描行过滤器无效。");
        }
    }

    internal static int Paeth(int left, int up, int diagonal)
    {
        int prediction = left + up - diagonal;
        int a = Math.Abs(prediction - left), b = Math.Abs(prediction - up), c = Math.Abs(prediction - diagonal);
        return a <= b && a <= c ? left : b <= c ? up : diagonal;
    }
}
