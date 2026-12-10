using System.Buffers.Binary;
using System.IO.Compression;

namespace Jalium.Works.Engine;

/// <summary>Decodes the first image in a GIF into the document's portable PNG raster format.</summary>
internal static class RasterGifFrame
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++) crc = (crc & 1) == 0 ? crc >> 1 : 0xEDB88320u ^ (crc >> 1);
        return crc;
    }).ToArray();

    internal static bool Matches(ReadOnlySpan<byte> bytes) => bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8);

    internal static RasterAsset Read(ReadOnlySpan<byte> bytes, CancellationToken token, out bool animated)
    {
        if (!Matches(bytes) || bytes.Length > RasterAsset.MaximumImageBytes) throw Invalid();
        var source = new Blocks(bytes[6..]);
        int canvasWidth = source.Word(), canvasHeight = source.Word();
        if (canvasWidth == 0 || canvasHeight == 0 || (long)canvasWidth * canvasHeight > RasterAsset.MaximumPixelCount)
            throw Invalid();
        byte canvasFlags = source.Byte();
        int background = source.Byte();
        source.Byte(); // Pixel aspect ratio.
        var global = Palette(ref source, canvasFlags);
        int transparent = -1;
        while (source.Byte() is var separator && separator != 0x3B)
        {
            token.ThrowIfCancellationRequested();
            if (separator == 0x21)
            {
                byte kind = source.Byte();
                if (kind == 0xF9)
                {
                    if (source.Byte() != 4) throw Invalid();
                    byte flags = source.Byte();
                    source.Word();
                    int index = source.Byte();
                    transparent = (flags & 1) != 0 ? index : -1;
                    if (source.Byte() != 0) throw Invalid();
                }
                else source.SkipSubBlocks();
                continue;
            }
            if (separator != 0x2C) throw Invalid();
            int left = source.Word(), top = source.Word(), width = source.Word(), height = source.Word();
            if (width == 0 || height == 0 || left + width > canvasWidth || top + height > canvasHeight)
                throw Invalid();
            byte flagsFrame = source.Byte();
            var local = Palette(ref source, flagsFrame);
            var palette = local.IsEmpty ? global : local;
            if (palette.IsEmpty) throw Invalid();
            int codeSize = source.Byte();
            using var bitstream = new MemoryStream();
            while (source.Byte() is var count && count != 0) bitstream.Write(source.Take(count));
            byte[] indices = Decode(bitstream.GetBuffer().AsSpan(0, (int)bitstream.Length), codeSize, width * height, token);
            animated = ContainsMoreImages(ref source);
            return Encode(canvasWidth, canvasHeight, width, height, left, top, (flagsFrame & 0x40) != 0,
                palette, global, background, transparent, indices, token);
        }
        throw Invalid();
    }

    private static byte[] Decode(ReadOnlySpan<byte> bits, int minimum, int pixels, CancellationToken token)
    {
        if (minimum is < 2 or > 8) throw Invalid();
        int clear = 1 << minimum, stop = clear + 1, next = stop + 1, width = minimum + 1;
        Span<ushort> prefixes = stackalloc ushort[4096];
        Span<byte> suffixes = stackalloc byte[4096], stack = stackalloc byte[4097];
        var output = new byte[pixels];
        int written = 0, previous = -1, bit = 0;
        byte first = 0;
        while (bit + width <= bits.Length * 8)
        {
            if ((written & 4095) == 0) token.ThrowIfCancellationRequested();
            int offset = bit >> 3;
            int value = bits[offset];
            if (offset + 1 < bits.Length) value |= bits[offset + 1] << 8;
            if (offset + 2 < bits.Length) value |= bits[offset + 2] << 16;
            int code = (value >> (bit & 7)) & ((1 << width) - 1);
            bit += width;
            if (code == clear)
            {
                next = stop + 1;
                width = minimum + 1;
                previous = -1;
                continue;
            }
            if (code == stop)
                return written == output.Length ? output : throw Invalid();
            int initial = code, depth = 0;
            if (code > next || (previous < 0 && code >= clear)) throw Invalid();
            if (code == next)
            {
                stack[depth++] = first;
                code = previous;
            }
            while (code >= clear)
            {
                if (code <= stop || code >= next || depth == 4096) throw Invalid();
                stack[depth++] = suffixes[code];
                code = prefixes[code];
            }
            first = (byte)code;
            stack[depth++] = first;
            if (depth > output.Length - written) throw Invalid();
            while (depth != 0) output[written++] = stack[--depth];
            if (previous >= 0 && next < 4096)
            {
                prefixes[next] = (ushort)previous;
                suffixes[next++] = first;
                if (next == 1 << width && width < 12) width++;
            }
            previous = initial;
        }
        throw Invalid();
    }

    private static RasterAsset Encode(int canvasWidth, int canvasHeight, int width, int height, int left, int top, bool interlaced,
        ReadOnlySpan<byte> palette, ReadOnlySpan<byte> global, int background, int transparent, byte[] indices, CancellationToken token)
    {
        int[] rows = new int[height];
        if (interlaced)
        {
            int sourceRow = 0;
            ReadOnlySpan<int> starts = [0, 4, 2, 1], steps = [8, 8, 4, 2];
            for (int pass = 0; pass < starts.Length; pass++)
                for (int row = starts[pass]; row < height; row += steps[pass]) rows[row] = sourceRow++;
        }
        else for (int row = 0; row < height; row++) rows[row] = row;

        using var pixels = new MemoryStream();
        var scan = new byte[canvasWidth * 4 + 1];
        var backgroundPixel = new byte[4];
        if (transparent < 0 && background * 3 + 2 < global.Length)
        {
            global.Slice(background * 3, 3).CopyTo(backgroundPixel);
            backgroundPixel[3] = 255;
        }
        using (var encoder = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (int y = 0; y < canvasHeight; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < canvasWidth; x++) backgroundPixel.CopyTo(scan.AsSpan(1 + x * 4, 4));
                int relative = y - top;
                if (relative >= 0 && relative < height)
                {
                    int row = rows[relative] * width;
                    for (int x = 0; x < width; x++)
                    {
                        int index = indices[row + x];
                        if (index == transparent) continue;
                        int color = index * 3, target = ((left + x) * 4) + 1;
                        if (color + 2 >= palette.Length) throw Invalid();
                        palette.Slice(color, 3).CopyTo(scan.AsSpan(target, 3));
                        scan[target + 3] = 255;
                    }
                }
                encoder.Write(scan);
                if (pixels.Length > RasterAsset.MaximumImageBytes) throw Invalid();
            }
        }
        using var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, canvasWidth);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], canvasHeight);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, pixels.GetBuffer().AsSpan(0, (int)pixels.Length));
        WriteChunk(png, "IEND"u8, []);
        return RasterAsset.Read(png.GetBuffer().AsSpan(0, (int)png.Length));
    }

    private static void WriteChunk(Stream png, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(field, value.Length);
        png.Write(field);
        png.Write(name);
        png.Write(value);
        uint crc = uint.MaxValue;
        foreach (byte item in name) crc = CrcTable[(crc ^ item) & 255] ^ (crc >> 8);
        foreach (byte item in value) crc = CrcTable[(crc ^ item) & 255] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(field, ~crc);
        png.Write(field);
    }

    private static ReadOnlySpan<byte> Palette(ref Blocks source, byte flags) =>
        (flags & 0x80) != 0 ? source.Take(3 << ((flags & 7) + 1)) : [];

    private static bool ContainsMoreImages(ref Blocks source)
    {
        while (source.Byte() is var marker && marker != 0x3B)
        {
            if (marker == 0x2C) return true;
            if (marker != 0x21) throw Invalid();
            source.Byte();
            source.SkipSubBlocks();
        }
        return false;
    }

    private static InvalidDataException Invalid() => new("GIF 图片结构无效或超出容量。");

    private ref struct Blocks(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _offset;

        internal ReadOnlySpan<byte> Take(int length)
        {
            if (length > _bytes.Length - _offset) throw Invalid();
            var result = _bytes.Slice(_offset, length);
            _offset += length;
            return result;
        }

        internal byte Byte() => Take(1)[0];
        internal int Word() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        internal void SkipSubBlocks()
        {
            while (Byte() is var size && size != 0) Take(size);
        }
    }
}
