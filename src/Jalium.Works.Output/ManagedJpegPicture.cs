using System.Buffers.Binary;
using System.Numerics;

namespace Jalium.Works.Output;

/// <summary>Encodes an eight-bit baseline JFIF preview with separate luma and chroma tables.</summary>
internal static class ManagedJpegPicture
{
    // Example quantization and Huffman tables from ITU-T T.81, Annex K.
    private static ReadOnlySpan<byte> LumaQuantization => [
        16,11,10,16,24,40,51,61, 12,12,14,19,26,58,60,55,
        14,13,16,24,40,57,69,56, 14,17,22,29,51,87,80,62,
        18,22,37,56,68,109,103,77, 24,35,55,64,81,104,113,92,
        49,64,78,87,103,121,120,101, 72,92,95,98,112,100,103,99
    ];
    private static ReadOnlySpan<byte> ChromaQuantization => [
        17,18,24,47,99,99,99,99, 18,21,26,66,99,99,99,99,
        24,26,56,99,99,99,99,99, 47,66,99,99,99,99,99,99,
        99,99,99,99,99,99,99,99, 99,99,99,99,99,99,99,99,
        99,99,99,99,99,99,99,99, 99,99,99,99,99,99,99,99
    ];

    private static readonly HuffmanTable LumaDc = new(0x00, "00010501010101010100000000000000",
        "000102030405060708090A0B");
    private static readonly HuffmanTable ChromaDc = new(0x01, "00030101010101010101010000000000",
        "000102030405060708090A0B");
    private static readonly HuffmanTable LumaAc = new(0x10, "0002010303020403050504040000017D",
        "01020300041105122131410613516107227114328191A1082342B1C11552D1F02433627282090A161718191A25262728292A" +
        "3435363738393A434445464748494A535455565758595A636465666768696A737475767778797A838485868788898A92939495969798999A" +
        "A2A3A4A5A6A7A8A9AAB2B3B4B5B6B7B8B9BAC2C3C4C5C6C7C8C9CAD2D3D4D5D6D7D8D9DAE1E2E3E4E5E6E7E8E9EA" +
        "F1F2F3F4F5F6F7F8F9FA");
    private static readonly HuffmanTable ChromaAc = new(0x11, "00020102040403040705040400010277",
        "000102031104052131061241510761711322328108144291A1B1C109233352F0156272D10A162434E125F11718191A262728292A" +
        "35363738393A434445464748494A535455565758595A636465666768696A737475767778797A82838485868788898A92939495969798999A" +
        "A2A3A4A5A6A7A8A9AAB2B3B4B5B6B7B8B9BAC2C3C4C5C6C7C8C9CAD2D3D4D5D6D7D8D9DAE2E3E4E5E6E7E8E9EA" +
        "F2F3F4F5F6F7F8F9FA");

    internal static byte[]? Encode(DecodedRaster picture, ReadOnlySpan<byte> original, int byteLimit, CancellationToken token)
    {
        // JPEG output retains full chroma resolution for signage and screenshots stored as photos.
        using var data = new MemoryStream();
        data.Write([0xff, 0xd8]);
        WriteSegment(data, 0xe0, [0x4a, 0x46, 0x49, 0x46, 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        if (!original.IsEmpty) WriteSourceMetadata(data, original);
        var luma = QuantizeTable(LumaQuantization);
        var chroma = QuantizeTable(ChromaQuantization);
        WriteQuantization(data, 0, luma);
        WriteQuantization(data, 1, chroma);
        Span<byte> frame = [8, 0, 0, 0, 0, 3, 1, 0x11, 0, 2, 0x11, 1, 3, 0x11, 1];
        BinaryPrimitives.WriteUInt16BigEndian(frame[1..], checked((ushort)picture.Height));
        BinaryPrimitives.WriteUInt16BigEndian(frame[3..], checked((ushort)picture.Width));
        WriteSegment(data, 0xc0, frame);
        LumaDc.Write(data); LumaAc.Write(data);
        ChromaDc.Write(data); ChromaAc.Write(data);
        WriteSegment(data, 0xda, [3, 1, 0, 2, 0x11, 3, 0x11, 0, 63, 0]);

        var bits = new EntropyWriter(data);
        Span<float> lumaSamples = stackalloc float[64], blueSamples = stackalloc float[64], redSamples = stackalloc float[64];
        int dcY = 0, dcCb = 0, dcCr = 0;
        for (int top = 0; top < picture.Height; top += 8)
        {
            token.ThrowIfCancellationRequested();
            for (int left = 0; left < picture.Width; left += 8)
            {
                ReadBlock(picture, left, top, lumaSamples, blueSamples, redSamples);
                dcY = WriteBlock(bits, lumaSamples, luma, LumaDc, LumaAc, dcY);
                dcCb = WriteBlock(bits, blueSamples, chroma, ChromaDc, ChromaAc, dcCb);
                dcCr = WriteBlock(bits, redSamples, chroma, ChromaDc, ChromaAc, dcCr);
            }
            if (data.Length > byteLimit) return null;
        }
        bits.Finish();
        data.Write([0xff, 0xd9]);
        return data.Length <= byteLimit ? data.ToArray() : null;
    }

    private static void ReadBlock(DecodedRaster picture, int left, int top,
        Span<float> luma, Span<float> blue, Span<float> red)
    {
        for (int y = 0; y < 8; y++)
        {
            int row = Math.Min(top + y, picture.Height - 1) * picture.Width;
            for (int x = 0; x < 8; x++)
            {
                int offset = (row + Math.Min(left + x, picture.Width - 1)) * 4, index = y * 8 + x;
                float r = picture.Pixels[offset], g = picture.Pixels[offset + 1], b = picture.Pixels[offset + 2];
                float brightness = .299f * r + .587f * g + .114f * b;
                luma[index] = brightness - 128;
                blue[index] = (b - brightness) / 1.772f;
                red[index] = (r - brightness) / 1.402f;
            }
        }
    }

    private static int WriteBlock(EntropyWriter output, ReadOnlySpan<float> samples, ReadOnlySpan<byte> table,
        HuffmanTable dc, HuffmanTable ac, int previousDc)
    {
        Span<float> horizontal = stackalloc float[64];
        Span<int> coefficients = stackalloc int[64];
        var basis = RasterAssetDecoder.JpegTransformBasis;
        for (int y = 0; y < 8; y++)
            for (int u = 0; u < 8; u++)
            {
                float sum = 0;
                for (int x = 0; x < 8; x++) sum += samples[y * 8 + x] * basis[x * 8 + u];
                horizontal[y * 8 + u] = sum;
            }

        for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
            {
                float sum = 0;
                for (int y = 0; y < 8; y++) sum += horizontal[y * 8 + u] * basis[y * 8 + v];
                int index = v * 8 + u;
                coefficients[index] = (int)MathF.Round(sum / table[index]);
            }

        int currentDc = coefficients[0];
        WriteCoefficient(output, dc, 0, currentDc - previousDc);
        int zeros = 0;
        foreach (int index in RasterAssetDecoder.JpegZigZag[1..])
        {
            int value = coefficients[index];
            if (value == 0) { zeros++; continue; }
            while (zeros >= 16)
            {
                ac.WriteCode(output, 0xf0);
                zeros -= 16;
            }
            WriteCoefficient(output, ac, zeros, value);
            zeros = 0;
        }
        if (zeros > 0) ac.WriteCode(output, 0);
        return currentDc;
    }

    private static void WriteCoefficient(EntropyWriter output, HuffmanTable table, int zeros, int value)
    {
        int length = BitOperations.Log2((uint)Math.Abs(value) | 1) + (value == 0 ? 0 : 1);
        table.WriteCode(output, (zeros << 4) | length);
        if (length != 0) output.Write(value < 0 ? value + (1 << length) - 1 : value, length);
    }

    private static byte[] QuantizeTable(ReadOnlySpan<byte> source)
    {
        const int quality = 86;
        var result = new byte[64];
        for (int i = 0; i < result.Length; i++)
            result[i] = (byte)Math.Max(1, (source[i] * (200 - quality * 2) + 50) / 100);
        return result;
    }

    private static void WriteQuantization(Stream data, byte id, ReadOnlySpan<byte> table)
    {
        Span<byte> segment = stackalloc byte[65];
        segment[0] = id;
        var order = RasterAssetDecoder.JpegZigZag;
        for (int i = 0; i < order.Length; i++) segment[i + 1] = table[order[i]];
        WriteSegment(data, 0xdb, segment);
    }

    private static void WriteSegment(Stream data, byte marker, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = [0xff, marker, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], checked((ushort)(payload.Length + 2)));
        data.Write(header);
        data.Write(payload);
    }

    private sealed class HuffmanTable
    {
        private readonly byte[] _body;
        private readonly (int Bits, int Length)[] _symbols = new (int, int)[256];

        internal HuffmanTable(byte id, string lengths, string symbols)
        {
            _body = [id, .. Convert.FromHexString(lengths), .. Convert.FromHexString(symbols)];
            int code = 0, index = 17;
            for (int length = 1; length <= 16; length++)
            {
                for (int i = 0; i < _body[length]; i++)
                    _symbols[_body[index++]] = (code++, length);
                code <<= 1;
            }
            if (index != _body.Length) throw new InvalidDataException("JPEG Huffman table is inconsistent.");
        }

        internal void Write(Stream output) => WriteSegment(output, 0xc4, _body);
        internal void WriteCode(EntropyWriter output, int symbol)
        {
            var (bits, length) = _symbols[symbol];
            if (length == 0) throw new InvalidDataException("JPEG coefficient is outside the baseline table.");
            output.Write(bits, length);
        }
    }

    private sealed class EntropyWriter(Stream output)
    {
        private int _bits, _count;
        internal void Write(int bits, int count)
        {
            _bits = (_bits << count) | bits;
            _count += count;
            while (_count >= 8)
            {
                _count -= 8;
                byte value = (byte)(_bits >> _count);
                output.WriteByte(value);
                if (value == 0xff) output.WriteByte(0);
            }
            _bits &= (1 << _count) - 1;
        }

        internal void Finish()
        {
            if (_count != 0)
            {
                int padding = 8 - _count;
                Write((1 << padding) - 1, padding);
            }
        }
    }

    private static void WriteSourceMetadata(Stream output, ReadOnlySpan<byte> source)
    {
        int offset = 2, orientation = 1;
        int profileCount = 0, profileSegments = 0;
        var indices = new HashSet<byte>();
        bool rgbProfile = false;
        while (offset < source.Length && source[offset++] == 0xff)
        {
            while (offset < source.Length && source[offset] == 0xff) offset++;
            if (offset >= source.Length) break;
            int marker = source[offset++];
            if (marker is 0xda or 0xd9) break;
            if (marker == 1) continue;
            if (source.Length - offset < 2) throw new InvalidDataException("JPEG 元数据截断。");
            int size = BinaryPrimitives.ReadUInt16BigEndian(source[offset..]);
            if (size < 2 || size > source.Length - offset) throw new InvalidDataException("JPEG 元数据长度无效。");
            var body = source.Slice(offset + 2, size - 2);
            offset += size;
            if (marker == 0xe1 && body.StartsWith("Exif\0\0"u8))
                orientation = ReadOrientation(body[6..]);
            if (marker != 0xe2) continue;
            if (body.StartsWith("MPF\0"u8)) throw new NotSupportedException("多图像 JPEG 需要使用原图。");
            if (!body.StartsWith("ICC_PROFILE\0"u8)) continue;
            if (body.Length < 14 || body[12] == 0 || body[12] > body[13] ||
                (profileCount != 0 && profileCount != body[13]) || !indices.Add(body[12]))
                throw new InvalidDataException("JPEG 的 ICC 颜色配置无效。");
            profileCount = body[13];
            profileSegments++;
            if (body[12] == 1) rgbProfile = body.Length >= 34 && body.Slice(30, 4).SequenceEqual("RGB "u8);
            WriteSegment(output, 0xe2, body);
        }
        if (profileCount != 0 && (!rgbProfile || profileSegments != profileCount))
            throw new NotSupportedException("这张 JPEG 的颜色配置需要使用原图。");
        if (orientation == 1) return;
        // The derivative retains the orientation without the original thumbnail or obsolete dimensions.
        Span<byte> exif = [
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8,
            0, 1, 1, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0
        ];
        WriteSegment(output, 0xe1, exif);
    }

    private static int ReadOrientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8 || !(tiff.StartsWith("II"u8) || tiff.StartsWith("MM"u8)))
            throw new NotSupportedException("JPEG 的方向元数据需要使用原图。");
        bool little = tiff[0] == 'I';
        ushort Read16(ReadOnlySpan<byte> data) => little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);
        uint Read32(ReadOnlySpan<byte> data) => little ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);
        uint start = Read32(tiff[4..]);
        if (Read16(tiff[2..]) != 42 || start > tiff.Length - 2)
            throw new NotSupportedException("JPEG 的方向元数据需要使用原图。");
        var directory = tiff[(int)start..];
        int entries = Read16(directory);
        if (entries > (directory.Length - 2) / 12)
            throw new NotSupportedException("JPEG 的方向元数据需要使用原图。");
        for (int i = 0; i < entries; i++)
        {
            var entry = directory.Slice(2 + 12 * i, 12);
            if (Read16(entry) != 0x0112) continue;
            int orientation = Read16(entry[8..]);
            if (Read16(entry[2..]) == 3 && Read32(entry[4..]) == 1 && orientation is >= 1 and <= 8)
                return orientation;
            throw new NotSupportedException("JPEG 的方向元数据需要使用原图。");
        }
        return 1;
    }
}
