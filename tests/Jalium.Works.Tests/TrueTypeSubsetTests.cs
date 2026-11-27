using System.Buffers.Binary;
using System.Text;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class TrueTypeSubsetTests
{
    private const uint Head = 0x68656164, Glyf = 0x676C7966, Loca = 0x6C6F6361, Signature = 0x44534947;

    [Fact]
    public void ReopensWithStableIdsAndTransitiveCompoundOutlines()
    {
        var original = Open(Fixture());
        Assert.Equal(original.CreateStandaloneFont().Length, original.StandaloneFontSize);
        Assert.True(original.TryCreateSubset([4, 6, 4], 4096, out var bytes));
        var subset = Open(bytes);
        Assert.Equal(original.GlyphCount, subset.GlyphCount);
        Assert.Equal(original.PostScriptName, subset.PostScriptName);
        Assert.Equal(4, subset.FindGlyph(0x20000));
        Assert.Equal(3, subset.FindGlyph('é'));
        Assert.Equal(1, subset.FindGlyph('A'));
        Assert.Equal(6, subset.FindGlyph(' '));
        Assert.Equal(0, subset.FindGlyph('Z'));
        Assert.Null(subset.GetGlyphBounds(5));
        Assert.Null(subset.GetGlyphBounds(7));
        Assert.Equal(0, U16(subset.GetTable(Head).Span, 50));
        Assert.Empty(subset.GetTable(Signature).ToArray());
        foreach (ushort glyph in new ushort[] { 0, 1, 2, 3, 4, 6 }) AssertOutline(original, subset, glyph);
        Assert.Equal(original.GetAdvance(6), subset.GetAdvance(6));
        AssertChecksums(bytes);

        Assert.True(original.TryCreateSubset([4, 6], bytes.Length, out var atLimit));
        Assert.Equal(bytes, atLimit);
        Assert.False(original.TryCreateSubset([4, 6], bytes.Length - 1, out var tooLarge));
        Assert.Null(tooLarge);
    }

    [Fact]
    public void RejectsUnlicensedUnsupportedAndCyclicFontsWithoutPublishingBytes()
    {
        foreach (int flags in new[] { 0x0100, 0x0002, 0x0204 })
        {
            Assert.False(Open(Fixture(flags: flags)).TryCreateSubset([1], 4096, out var unlicensed));
            Assert.Null(unlicensed);
        }
        Assert.False(Open(Fixture(variation: true)).TryCreateSubset([1], 4096, out _));
        var original = Open(Fixture());
        Assert.False(original.TryCreateSubset([7], 4096, out var cyclic));
        Assert.Null(cyclic);
        Assert.False(original.TryCreateSubset([8], 4096, out _));
        Assert.False(original.TryCreateSubset(new ushort[65_536], 4096, out _));
        Assert.Throws<OperationCanceledException>(() => original.TryCreateSubset([1], 4096, out _, new(true)));
    }

    [Fact]
    public void CompactsManyNonsequentialBmpMappingsWithUnmappedHoles()
    {
        const int count = 9000;
        var original = Open(Fixture(denseMapping: count));
        Assert.True(original.TryCreateSubset([1, 5], 64 * 1024, out var bytes));
        var subset = Open(bytes);
        for (int scalar = 0x3000; scalar < 0x3000 + count; scalar++)
            Assert.Equal(original.FindGlyph(scalar), subset.FindGlyph(scalar));
        AssertChecksums(bytes);
    }

    [Fact]
    public void MicrosoftYaHeiRetainsActualHanAndCompoundAccentOutlines()
    {
        if (!OperatingSystem.IsWindows()) return;
        var font = InstalledOpenTypeFontCatalog.Shared.Match("Microsoft YaHei", false, false)?.Font;
        if (font is null) return; // Windows installs this family with its Simplified Chinese font capability.
        Assert.True(font.TryOpen(out var original));
        Assert.Equal(0, original.EmbeddingFlags & 0x0100);
        const string text = "申请文档规格及繁體資料中国日本风雨入夏 Àé";
        var selected = text.Select(value => original.FindGlyph(value)).Distinct().ToArray();
        Assert.DoesNotContain((ushort)0, selected);
        Assert.True(original.TryCreateSubset(selected, 512 * 1024, out var bytes));
        Assert.True(bytes.Length < original.StandaloneFontSize / 5);
        var subset = Open(bytes);
        Assert.Equal(original.GlyphCount, subset.GlyphCount);
        Assert.Equal(original.StandaloneFontSize, original.CreateStandaloneFont().Length);
        foreach (char scalar in text)
        {
            ushort id = original.FindGlyph(scalar);
            Assert.Equal(id, subset.FindGlyph(scalar));
            AssertOutline(original, subset, id);
        }
        Assert.Equal(0, subset.FindGlyph('Z'));
        Assert.True(IsCompound(original, original.FindGlyph('é')));
        Assert.True(IsCompound(subset, subset.FindGlyph('é')));
        AssertChecksums(bytes);

        var more = Enumerable.Range(0x4E00, 800).Select(original.FindGlyph).Where(id => id != 0).ToArray();
        Assert.True(original.TryCreateSubset(more, 2 * 1024 * 1024, out var large));
        var reopened = Open(large);
        Assert.Equal(1, U16(reopened.GetTable(Head).Span, 50));
        AssertOutline(original, reopened, more[^1]);
        AssertChecksums(large);
    }

    private static bool IsCompound(ManagedOpenTypeFace face, ushort glyph)
    {
        var loca = face.GetTable(Loca).Span;
        int offset = U16(face.GetTable(Head).Span, 50) == 1 ? (int)U32(loca, glyph * 4) : 2 * U16(loca, glyph * 2);
        return (short)U16(face.GetTable(Glyf).Span, offset) < 0;
    }

    private static ManagedOpenTypeFace Open(byte[] bytes)
    {
        Assert.True(ManagedOpenTypeFace.TryOpen(bytes, 0, out var face));
        return face;
    }

    private static void AssertOutline(ManagedOpenTypeFace original, ManagedOpenTypeFace subset, ushort glyph)
    {
        Assert.Equal(original.GetAdvance(glyph), subset.GetAdvance(glyph));
        Assert.Equal(original.GetLeftSideBearing(glyph), subset.GetLeftSideBearing(glyph));
        Assert.Equal(original.GetGlyphBounds(glyph), subset.GetGlyphBounds(glyph));
        Assert.True(original.TryReadOutline(glyph, out var expected));
        Assert.True(subset.TryReadOutline(glyph, out var actual));
        Assert.Equal(expected.Contours.Length, actual.Contours.Length);
        for (int index = 0; index < expected.Contours.Length; index++) Assert.Equal(expected.Contours[index], actual.Contours[index]);
    }

    private static void AssertChecksums(byte[] font)
    {
        Assert.Equal(0xB1B0AFBAu, Sum(font));
        int count = U16(font, 4);
        uint previous = 0;
        for (int index = 0; index < count; index++)
        {
            int record = 12 + index * 16;
            uint tag = U32(font, record);
            int offset = (int)U32(font, record + 8), length = (int)U32(font, record + 12);
            Assert.True(tag > previous);
            previous = tag;
            Assert.Equal(0, offset % 4);
            var bytes = font.AsSpan(offset, (length + 3) & ~3).ToArray();
            if (tag == Head) bytes.AsSpan(8, 4).Clear();
            Assert.Equal(U32(font, record + 4), Sum(bytes));
        }

        static uint Sum(ReadOnlySpan<byte> data)
        {
            uint checksum = 0;
            for (int index = 0; index < data.Length; index += 4) checksum = unchecked(checksum + U32(data, index));
            return checksum;
        }
    }

    private static byte[] Fixture(int flags = 8, bool variation = false, int denseMapping = 0)
    {
        byte[][] outlines = [Rectangle(), Rectangle(), Rectangle(), Composite(1, 2), Composite(3), Rectangle(), [], Composite(7)];
        byte[] head = new byte[54], hhea = new byte[36], hmtx = new byte[outlines.Length * 4], maxp = new byte[32],
            os2 = new byte[96], post = new byte[32], loca = new byte[(outlines.Length + 1) * 4];
        Set32(head, 0, 0x00010000);
        Set32(head, 12, 0x5F0F3CF5);
        Set16(head, 18, 1000);
        Set16(head, 50, 1);
        Set32(hhea, 0, 0x00010000);
        Set16(hhea, 4, 850);
        Set16(hhea, 6, -200);
        Set16(hhea, 34, outlines.Length);
        Set32(maxp, 0, 0x00010000);
        Set16(maxp, 4, outlines.Length);
        Set16(os2, 0, 4);
        Set16(os2, 4, 400);
        Set16(os2, 6, 5);
        Set16(os2, 8, flags);
        Set32(post, 0, 0x00030000);
        for (int glyph = 0, offset = 0; glyph < outlines.Length; glyph++)
        {
            Set16(hmtx, glyph * 4, 620 + glyph * 6);
            Set16(hmtx, glyph * 4 + 2, -3 + glyph * 2);
            offset += outlines[glyph].Length;
            Set32(loca, (glyph + 1) * 4, offset);
        }

        (int Scalar, int Glyph)[] maps = denseMapping == 0 ? [(' ', 6), ('A', 1), ('Z', 5), ('é', 3), (0x20000, 4)]
            : Enumerable.Range(0, denseMapping).Where(index => index % 33 != 0)
                .Select(index => (0x3000 + index, (index & 1) == 0 ? 1 : 5)).ToArray();
        byte[] cmap = new byte[28 + maps.Length * 12];
        Set16(cmap, 2, 1);
        Set16(cmap, 4, 3);
        Set16(cmap, 6, 10);
        Set32(cmap, 8, 12);
        Set16(cmap, 12, 12);
        Set32(cmap, 16, cmap.Length - 12);
        Set32(cmap, 24, maps.Length);
        for (int index = 0; index < maps.Length; index++)
        {
            int offset = 28 + index * 12;
            Set32(cmap, offset, maps[index].Scalar);
            Set32(cmap, offset + 4, maps[index].Scalar);
            Set32(cmap, offset + 8, maps[index].Glyph);
        }

        byte[] nameText = Encoding.BigEndianUnicode.GetBytes("JaliumSubset");
        byte[] name = new byte[18 + nameText.Length];
        Set16(name, 2, 1);
        Set16(name, 4, 18);
        Set16(name, 6, 3);
        Set16(name, 8, 1);
        Set16(name, 10, 0x409);
        Set16(name, 12, 6);
        Set16(name, 14, nameText.Length);
        nameText.CopyTo(name, 18);

        List<(string Tag, byte[] Bytes)> tables =
        [
            ("head", head), ("hhea", hhea), ("hmtx", hmtx), ("maxp", maxp), ("OS/2", os2), ("post", post),
            ("loca", loca), ("glyf", outlines.SelectMany(outline => outline).ToArray()), ("cmap", cmap), ("name", name), ("DSIG", new byte[7])
        ];
        if (variation) tables.Add(("fvar", new byte[16]));
        int data = 12 + tables.Count * 16;
        var font = new byte[data + tables.Sum(table => (table.Bytes.Length + 3) & ~3)];
        Set32(font, 0, 0x10000);
        Set16(font, 4, tables.Count);
        for (int index = 0; index < tables.Count; index++)
        {
            var (tag, bytes) = tables[index];
            int record = 12 + index * 16;
            Encoding.ASCII.GetBytes(tag).CopyTo(font, record);
            Set32(font, record + 8, data);
            Set32(font, record + 12, bytes.Length);
            bytes.CopyTo(font, data);
            data += (bytes.Length + 3) & ~3;
        }
        return font;

        static byte[] Rectangle() =>
        [
            0, 1, 0, 0, 0, 0, 0, 127, 0, 127, 0, 3, 0, 0,
            0x31, 0x33, 0x35, 0x23, 127, 127, 127, 0
        ];

        static byte[] Composite(params ushort[] components)
        {
            var bytes = new byte[10 + components.Length * 6];
            Set16(bytes, 0, -1);
            Set16(bytes, 6, 200);
            Set16(bytes, 8, 200);
            for (int index = 0; index < components.Length; index++)
            {
                int at = 10 + index * 6;
                Set16(bytes, at, index + 1 < components.Length ? 0x22 : 0x02);
                Set16(bytes, at + 2, components[index]);
                bytes[at + 4] = (byte)(index * 20);
                bytes[at + 5] = (byte)(index * 50);
            }
            return bytes;
        }
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
    private static void Set16(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteUInt16BigEndian(data[offset..], (ushort)value);
    private static void Set32(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteUInt32BigEndian(data[offset..], (uint)value);
}
