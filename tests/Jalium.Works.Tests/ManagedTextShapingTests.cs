using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Jalium.Works.Output;
using SkiaSharp;
using Hb = HarfBuzzSharp;

namespace Jalium.Works.Tests;

public sealed class ManagedTextShapingTests
{
    [Theory]
    [InlineData("Arabic", "سلام", 0, 4, true)]
    [InlineData("Arabic", "سلام", 0, 1, true)]
    [InlineData("Arabic", "سلام", 1, 3, true)]
    [InlineData("Arabic", "بِسْمِ", 0, 6, true)]
    [InlineData("Arabic", "لَا", 0, 3, true)]
    [InlineData("Arabic", "ا\u0654", 0, 2, true)]
    [InlineData("Arabic", "(سلام)", 0, 6, true)]
    [InlineData("Arabic", "س\u200Dل\u200Dا\u200Dم", 0, 7, true)]
    [InlineData("Arabic", "س\u200Cل\u200Cا\u200Cم", 0, 7, true)]
    [InlineData("Hebrew", "שָׁלוֹם", 0, 7, true)]
    [InlineData("Hebrew", "קֶשֶׁר", 0, 6, true)]
    [InlineData("Latin", "AV office", 0, 9, false)]
    [InlineData("Common", "١٢٣", 0, 3, false)]
    public void MatchesGlyphsClustersAndDesignPositions(string script, string text, int start, int count, bool rtl)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        byte[] bytes = ReadFixtureFont();
        Assert.True(ManagedOpenTypeFace.TryOpen(bytes, 0, out var face));
        Assert.True(ManagedOpenTypeShaper.TryShape(face, text, start, count, Enum.Parse<OpenTypeShapingScript>(script), rtl,
            out var shaped));

        using var blob = DuplicateFont(bytes);
        using var referenceFace = new Hb.Face(blob, 0);
        using var reference = new Hb.Font(referenceFace);
        reference.SetFunctionsOpenType();
        reference.SetScale((int)referenceFace.UnitsPerEm, (int)referenceFace.UnitsPerEm);
        using var buffer = new Hb.Buffer();
        buffer.AddUtf16(text, start, count);
        buffer.Direction = rtl ? Hb.Direction.RightToLeft : Hb.Direction.LeftToRight;
        buffer.GuessSegmentProperties();
        reference.Shape(buffer);
        var expected = buffer.GlyphInfos.Zip(buffer.GlyphPositions, (glyph, position) =>
            new OpenTypeShapedGlyph((ushort)glyph.Codepoint, (int)glyph.Cluster, position.XAdvance, position.XOffset, position.YOffset)).ToArray();
        Assert.Equal(expected, shaped);
    }

    [Theory]
    [InlineData("Thai", "Tahoma", "Noto Sans Thai", "น้ำ ปู่ กำลัง")]
    [InlineData("Lao", "Leelawadee UI", "Noto Sans Lao", "ນ້ຳ ກຳລັງ")]
    [InlineData("Bengali", "Nirmala UI", "Noto Sans Bengali", "কো র্ক্ষো অ্যাপ ক্‍ষ ক্‌ষ")]
    [InlineData("Gurmukhi", "Nirmala UI", "Noto Sans Gurmukhi", "ਪੰਜਾਬੀ ਭਾਸ਼ਾ ਪ੍ਰੀਤ ਸਿੱਖ ਫ਼ਰਕ")]
    [InlineData("Gujarati", "Nirmala UI", "Noto Sans Gujarati", "ગુજરાતી ભાષા કર્મ દૃષ્ટિ શિક્ષણ વિશ્વ")]
    [InlineData("Tamil", "Nirmala UI", "Noto Sans Tamil", "தமிழ் மொழி கொடி ஓர் கௌரி ஸ்ரீ க்ஷே")]
    public void CompoundVowelsAndShapedConsonantsMatchTheFontReference(string script, string windowsFamily, string linuxFamily,
        string text)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        string family = OperatingSystem.IsWindows() ? windowsFamily : linuxFamily;
        using var typeface = SKFontManager.Default.MatchFamily(family, SKFontStyle.Normal);
        if (typeface is null || typeface.FamilyName != family) return;
        using var stream = typeface.OpenStream(out int index);
        Assert.NotNull(stream);
        var bytes = new byte[stream.Length];
        Assert.Equal(bytes.Length, stream.Read(bytes, bytes.Length));
        Assert.True(ManagedOpenTypeFace.TryOpen(bytes, index, out var face));
        Assert.True(ManagedOpenTypeShaper.TryShape(face, text, 0, text.Length, Enum.Parse<OpenTypeShapingScript>(script), false,
            out var shaped));

        using var blob = DuplicateFont(bytes);
        using var referenceFace = new Hb.Face(blob, (uint)index);
        using var reference = new Hb.Font(referenceFace);
        reference.SetFunctionsOpenType();
        reference.SetScale(face.UnitsPerEm, face.UnitsPerEm);
        using var buffer = new Hb.Buffer();
        buffer.AddUtf16(text);
        buffer.Direction = Hb.Direction.LeftToRight;
        buffer.GuessSegmentProperties();
        reference.Shape(buffer);
        var expected = buffer.GlyphInfos.Zip(buffer.GlyphPositions, (glyph, position) => new OpenTypeShapedGlyph(
            (ushort)glyph.Codepoint, (int)glyph.Cluster, position.XAdvance, position.XOffset, position.YOffset));
        Assert.Equal(expected, shaped);
    }

    [Fact]
    public void DevanagariUsesFontFormsAndKeepsOrthographicSyllablesTogether()
    {
        string? path = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "Nirmala.ttc")
            : LinuxFontIdentity.TryCreate(out var catalog)
                ? catalog.Match("Noto Sans Devanagari", false, false)?.SourcePath : null;
        if (!File.Exists(path)) return;
        byte[] bytes = File.ReadAllBytes(path!);
        Assert.True(ManagedOpenTypeFace.TryOpen(bytes, 0, out var face));
        using var blob = DuplicateFont(bytes);
        using var referenceFace = new Hb.Face(blob, 0);
        using var reference = new Hb.Font(referenceFace);
        reference.SetFunctionsOpenType();
        reference.SetScale(face.UnitsPerEm, face.UnitsPerEm);
        ushort space = face.FindGlyph(' ');
        foreach (string text in new[] { "कि", "क्षि", "हिन्दी", "कर्तव्य", "र्किं", "दृष्टि", "क़ि", "र्\u200Dक", "क्\u200Cष", "क्\u200Dष" })
        {
            Assert.True(ManagedOpenTypeShaper.TryShape(face, text, 0, text.Length, OpenTypeShapingScript.Devanagari, false, out var shaped));
            using var buffer = new Hb.Buffer();
            buffer.AddUtf16(text);
            buffer.Direction = Hb.Direction.LeftToRight;
            buffer.GuessSegmentProperties();
            reference.Shape(buffer);
            var expected = buffer.GlyphInfos.Zip(buffer.GlyphPositions, (glyph, position) =>
                new OpenTypeShapedGlyph((ushort)glyph.Codepoint, 0, position.XAdvance, position.XOffset, position.YOffset));
            Assert.Equal(Visible(expected), Visible(shaped));
            Assert.Equal(shaped.Select(glyph => glyph.Cluster).Order(), shaped.Select(glyph => glyph.Cluster));
            if (text is "कि" or "क्षि") Assert.All(shaped, glyph => Assert.Equal(0, glyph.Cluster));
        }

        IEnumerable<OpenTypeShapedGlyph> Visible(IEnumerable<OpenTypeShapedGlyph> glyphs) =>
            glyphs.Where(glyph => glyph.Id != space || glyph.Advance != 0).Select(glyph => glyph with { Cluster = 0 });
    }

    [Fact]
    public void RejectsMalformedLayoutBeforePublishingGlyphs()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        byte[] bytes = ReadFixtureFont();
        int count = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4));
        int record = Enumerable.Range(0, count).Select(index => 12 + 16 * index)
            .Single(index => bytes.AsSpan(index, 4).SequenceEqual("GSUB"u8));
        int offset = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(record + 8));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset), 0xffff);
        Assert.True(ManagedOpenTypeFace.TryOpen(bytes, 0, out var face));
        Assert.False(ManagedOpenTypeShaper.TryShape(face, "سلام", 0, 4, OpenTypeShapingScript.Arabic, true, out var shaped));
        Assert.Null(shaped);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            ManagedOpenTypeShaper.TryShape(face, "سلام", 0, 4, OpenTypeShapingScript.Arabic, true, out _, cancelled.Token));
    }

    private static byte[] ReadFixtureFont() => File.ReadAllBytes(OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")
        : "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf");

    private static Hb.Blob DuplicateFont(byte[] bytes)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { return new(handle.AddrOfPinnedObject(), bytes.Length, Hb.MemoryMode.Duplicate); }
        finally { handle.Free(); }
    }
}
