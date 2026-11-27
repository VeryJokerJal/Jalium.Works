using System.Buffers.Binary;
using SkiaSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private readonly Dictionary<SKTypeface, SKTypeface> _archiveTypefaces = [];
        internal bool ArchiveTextFonts { private get; init; }

        private SKTypeface NormalizeArchiveTypeface(SKTypeface face)
        {
            if (!ArchiveTextFonts) return face;
            if (_archiveTypefaces.TryGetValue(face, out var normalized)) return normalized;
            normalized = CreateStandaloneArchiveTypeface(face) ?? face;
            Own(normalized);
            _archiveTypefaces.Add(face, normalized);
            return normalized;
        }
    }

    // Skia can omit the font program when writing certain TrueType collection faces.
    // Repack the same face as a standalone sfnt before layout, preserving its glyph and Unicode maps.
    private static SKTypeface? CreateStandaloneArchiveTypeface(SKTypeface source)
    {
        var signature = new byte[4];
        using (var stream = source.OpenStream(out _))
            if (stream is null || stream.Read(signature, signature.Length) != signature.Length || !signature.AsSpan().SequenceEqual("ttcf"u8))
                return null;

        const uint os2Tag = 0x4F532F32, glyfTag = 0x676C7966, headTag = 0x68656164;
        const uint signatureTag = 0x44534947, variationsTag = 0x66766172;
        var tags = source.GetTableTags()?.Where(tag => tag != signatureTag).Order().ToArray();
        if (tags is not { Length: > 0 and <= 128 } || !tags.Contains(glyfTag) || !tags.Contains(headTag) || tags.Contains(variationsTag))
            return null;
        if (source.GetTableData(os2Tag) is not { Length: >= 10 } metrics ||
            BinaryPrimitives.ReadUInt16BigEndian(metrics.AsSpan(8, 2)) is not (0 or 4 or 8))
            return null;

        int dataOffset = 12 + tags.Length * 16;
        int truncatedLength = dataOffset;
        var lengths = new int[tags.Length];
        for (int i = 0; i < tags.Length; i++)
        {
            lengths[i] = source.GetTableSize(tags[i]);
            if (lengths[i] is < 0 or > 64 * 1024 * 1024 || truncatedLength + (long)lengths[i] > 64 * 1024 * 1024)
                return null;
            truncatedLength += Align(lengths[i]);
        }
        var font = new byte[truncatedLength];
        PutInt(0, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), (ushort)tags.Length);
        int power = System.Numerics.BitOperations.Log2((uint)tags.Length);
        ushort searchRange = (ushort)((1 << power) * 16);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(6), searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(8), (ushort)power);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(10), (ushort)(16 * tags.Length - searchRange));
        int adjustmentOffset = 0;
        for (int i = 0; i < tags.Length; i++)
        {
            int length = lengths[i];
            if (source.GetTableData(tags[i]) is not { } table || table.Length != length) return null;
            table.CopyTo(font, dataOffset);
            if (tags[i] == headTag)
            {
                if (length < 54) return null;
                adjustmentOffset = dataOffset + 8;
                PutInt(adjustmentOffset, 0);
            }
            int entry = 12 + i * 16;
            PutInt(entry, tags[i]);
            PutInt(entry + 4, Checksum(font.AsSpan(dataOffset, Align(length))));
            PutInt(entry + 8, (uint)dataOffset);
            PutInt(entry + 12, (uint)length);
            dataOffset += Align(length);
        }
        PutInt(adjustmentOffset, unchecked(0xB1B0AFBAu - Checksum(font)));
        using var data = SKData.CreateCopy(font);
        var face = SKTypeface.FromData(data);
        if (face is null || string.Equals(face.FamilyName, source.FamilyName, StringComparison.Ordinal) && face.GlyphCount == source.GlyphCount)
            return face;
        face.Dispose();
        return null;

        static int Align(int length) => (length + 3) & ~3;
        void PutInt(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(offset), value);
        static uint Checksum(ReadOnlySpan<byte> bytes)
        {
            uint checksum = 0;
            for (int i = 0; i < bytes.Length; i += 4)
                checksum = unchecked(checksum + BinaryPrimitives.ReadUInt32BigEndian(bytes[i..]));
            return checksum;
        }
    }
}
