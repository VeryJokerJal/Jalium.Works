using System.Runtime.InteropServices;
using Jalium.Works.Output;
using SkiaSharp;
using Hb = HarfBuzzSharp;

namespace Jalium.Works.Tests;

public sealed class WindowsTextShapingTests
{
    [Theory]
    [InlineData("Arial", "بِسْمِ (سلام)", true, 0)]
    [InlineData("Segoe UI", "שָׁלוֹם", true, 0)]
    [InlineData("Nirmala UI", "कि क्ष हिन्दी", false, 0)]
    [InlineData("Nirmala UI", "দৃষ্টি", false, 0)]
    [InlineData("Nirmala UI", "ਪੰਜਾਬੀ ਭਾਸ਼ਾ", false, 0)]
    [InlineData("Nirmala UI", "ગુજરાતી ભાષા", false, 0)]
    [InlineData("Nirmala UI", "ଓଡ଼ିଆ ଭାଷା", false, 0)]
    [InlineData("Nirmala UI", "தமிழ் மொழி", false, 0)]
    [InlineData("Nirmala UI", "తెలుగు భాష", false, 0)]
    [InlineData("Nirmala UI", "සිංහල භාෂාව", false, 0)]
    [InlineData("Leelawadee UI", "ภาษาไทย กำลัง สวัสดี", false, 0)]
    [InlineData("Tahoma", "ภาษาไทย กำลัง สวัสดี", false, 0)]
    [InlineData("Leelawadee UI", "ພາສາລາວ ສະບາຍດີ", false, 0)]
    [InlineData("Myanmar Text", "မြန်မာစာ", false, 0)]
    [InlineData("Leelawadee UI", "ភាសាខ្មែរ", false, 0)]
    public void MatchesExistingGlyphsPositionsAndLogicalClusters(string family, string text, bool rtl, int scriptAt)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063)) return;
        using var typeface = SKFontManager.Default.MatchFamily(family, SKFontStyle.Normal);
        Assert.NotNull(typeface);
        using var stream = typeface.OpenStream(out int faceIndex);
        Assert.NotNull(stream);
        var bytes = new byte[stream.Length];
        Assert.Equal(bytes.Length, stream.Read(bytes, bytes.Length));
        Assert.True(WindowsFontIdentity.TextShaper.TryCreate(out var shaper));
        using var lifetime = shaper;
        Assert.True(shaper.TryOpenFont(bytes, faceIndex, out var font));
        const float points = 17.5f;
        Assert.True(shaper.TryShape(font, text, scriptAt, rtl, points, "en-US", out var run));

        using var blob = DuplicateFont(bytes);
        using var face = new Hb.Face(blob, (uint)faceIndex);
        using var legacy = new Hb.Font(face);
        legacy.SetFunctionsOpenType();
        legacy.SetScale((int)face.UnitsPerEm, (int)face.UnitsPerEm);
        using var buffer = new Hb.Buffer();
        buffer.AddUtf16(text);
        buffer.Direction = rtl ? Hb.Direction.RightToLeft : Hb.Direction.LeftToRight;
        buffer.GuessSegmentProperties();
        legacy.Shape(buffer);
        float coord = 0, scale = points / face.UnitsPerEm;
        var expected = buffer.GlyphInfos.Zip(buffer.GlyphPositions, (glyph, position) =>
        {
            var value = new Glyph((int)glyph.Cluster, (ushort)glyph.Codepoint, coord + position.XOffset * scale, -position.YOffset * scale);
            coord += position.XAdvance * scale;
            return value;
        }).OrderBy(glyph => glyph.Cluster).ThenBy(glyph => glyph.Id).ThenBy(glyph => glyph.X).ToArray();

        var actual = new List<Glyph>();
        for (int offset = 0; offset < run.Map.Length;)
        {
            int first = offset++;
            while (offset < run.Map.Length && run.Map[offset] == run.Map[first]) offset++;
            int end = offset < run.Map.Length ? run.Map[offset] : run.Glyphs.Length;
            for (int glyph = run.Map[first]; glyph < end; glyph++)
                actual.Add(new(first, run.Glyphs[glyph], run.Origins[glyph].X, run.Origins[glyph].Y));
        }
        Assert.Equal(expected.Length, actual.Count);
        Assert.InRange(run.Advances.Sum() - coord, -.02f, .02f);
        foreach (var (oldGlyph, newGlyph) in expected.Zip(actual.OrderBy(glyph => glyph.Cluster).ThenBy(glyph => glyph.Id).ThenBy(glyph => glyph.X)))
        {
            Assert.Equal((oldGlyph.Cluster, oldGlyph.Id), (newGlyph.Cluster, newGlyph.Id));
            Assert.InRange(newGlyph.X - oldGlyph.X, -.02f, .02f);
            Assert.InRange(newGlyph.Y - oldGlyph.Y, -.02f, .02f);
        }
    }

    private static Hb.Blob DuplicateFont(byte[] bytes)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { return new(handle.AddrOfPinnedObject(), bytes.Length, Hb.MemoryMode.Duplicate); }
        finally { handle.Free(); }
    }

    private readonly record struct Glyph(int Cluster, ushort Id, float X, float Y);
}
