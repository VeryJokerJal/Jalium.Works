using System.Buffers.Binary;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class ManagedOpenTypeFontTests
{
    [Fact]
    public void PlacesLatinAndHanWithoutKerningAndKeepsSupplementaryUtf16Clusters()
    {
        var face = Face();
        Assert.True(ManagedOpenTypeFont.TryCreate(face, 10, out var font));
        Assert.Same(face, font.Face);
        Assert.Equal(10, font.Points);
        string text = "AV中 𠀀";
        Assert.True(font.TryPlace(text, out var run));
        Assert.Equal(new ushort[] { 1, 2, 3, 5, 4 }, run.Glyphs.Select(glyph => glyph.Id));
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, run.Glyphs.Select(glyph => glyph.OffsetUtf16));
        Assert.Equal(new[] { 1, 1, 1, 1, 2 }, run.Glyphs.Select(glyph => glyph.LengthUtf16));
        Assert.Equal(0x20000, run.Glyphs[^1].Scalar);
        Assert.Equal(new[] { 0f, 6.2f, 12.2f, 22.2f, 24.7f }, run.Glyphs.Select(glyph => MathF.Round(glyph.X, 1)));
        Assert.Equal(new[] { 6.2f, 6f, 10f, 2.5f, 10f }, run.Glyphs.Select(glyph => MathF.Round(glyph.Advance, 1)));
        Assert.True(font.TryMeasure(text, out float width));
        Assert.Equal(34.7f, run.Advance, 4);
        Assert.Equal(run.Advance, width);
    }

    [Fact]
    public void ReportsBaselineMetricsAndDesignInkWithNoBoundsForWhitespace()
    {
        Assert.True(ManagedOpenTypeFont.TryCreate(Face(), 10, out var font));
        Assert.Equal(new OpenTypeTextMetrics(-8, 2, 1), font.Metrics);
        Assert.True(font.HasInkBounds);
        Assert.True(font.TryMeasure(" A", out float width, out var ink));
        Assert.Equal(8.7f, width, 4);
        Assert.Equal(2.3f, ink.Left, 4);
        Assert.Equal(-7.1f, ink.Top, 4);
        Assert.Equal(8.5f, ink.Right, 4);
        Assert.Equal(.9f, ink.Bottom, 4);
        Assert.True(font.TryMeasure(" ", out float spacing, out var spaceInk));
        Assert.Equal(2.5f, spacing, 4);
        Assert.True(spaceInk.IsEmpty);
    }

    [Theory]
    [InlineData(770, 210, false, -7.7f, 2.1f, 1.2f)]
    [InlineData(1000, 300, false, -10f, 3f, 0f)]
    [InlineData(1000, 300, true, -7.6f, 1.6f, .55f)]
    public void WindowsLayoutUsesExternalLeadingOrRequestedTypographicMetrics(int ascent, int descent,
        bool useTypographicMetrics, float expectedAscent, float expectedDescent, float expectedLeading)
    {
        var face = Face(windowsMetrics: (ascent, descent, useTypographicMetrics));
        Assert.True(ManagedOpenTypeFont.TryCreateForWindowsLayout(face, 10, out var windows));
        Assert.Equal(expectedAscent, windows.Metrics.Ascent, 4);
        Assert.Equal(expectedDescent, windows.Metrics.Descent, 4);
        Assert.Equal(expectedLeading, windows.Metrics.Leading, 4);
        Assert.True(ManagedOpenTypeFont.TryCreate(face, 10, out var nominal));
        if (!useTypographicMetrics)
            Assert.Equal(new OpenTypeTextMetrics(-8, 2, 1), nominal.Metrics);
        Assert.True(windows.TryMeasure("AV", out float windowsAdvance));
        Assert.True(nominal.TryMeasure("AV", out float nominalAdvance));
        Assert.Equal(nominalAdvance, windowsAdvance);
    }

    [Fact]
    public void LinuxGridFitRoundsPhantomDistanceAtTheRasterizerPrecision()
    {
        var face = Face(preparation: [0xB0, 0x8E, 0x21]); // Push 142 then discard it.
        Assert.True(ManagedOpenTypeFace.GridFitMetrics.TryCreate(face, out var gridFit));
        Assert.True(ManagedOpenTypeFont.TryCreateForLinuxLayout(gridFit, 7.5f, out var font));
        Assert.True(font.TryPlace("AV A", out var run));
        Assert.All(run.Glyphs, glyph => Assert.True(gridFit.HasNaturalOutlineOrigin(glyph.Id)));
        Assert.Equal(new[] { 6f, 5f, 2f, 6f }, run.Glyphs.Select(glyph => glyph.Advance));
        Assert.Equal(new[] { 0f, 6f, 11f, 13f }, run.Glyphs.Select(glyph => glyph.X));
        Assert.Equal(new OpenTypeTextMetrics(-6, 1.5f, .75f), font.Metrics);
        Assert.False(font.TryMeasure("A", out _, out _));
        Assert.False(ManagedOpenTypeFont.TryCreateForLinuxLayout(gridFit, 0.99f, out _));

        var displaced = Face(preparation: [0x00], leftSideBearing: 30);
        Assert.True(ManagedOpenTypeFace.GridFitMetrics.TryCreate(displaced, out var displacedGrid));
        Assert.True(displacedGrid.TryGetOutlineOrigin(displaced.FindGlyph('A'), out int origin));
        Assert.False(displacedGrid.HasNaturalOutlineOrigin(displaced.FindGlyph('A')));
        Assert.NotEqual(0, origin);
    }

    [Fact]
    public void LinuxGridFitDeclinesInstructionsThatCanChangeCompatibility()
    {
        Assert.False(ManagedOpenTypeFace.GridFitMetrics.TryCreate(Face(), out _));
        Assert.False(ManagedOpenTypeFace.GridFitMetrics.TryCreate(Face(preparation: [0x8E]), out _));
        Assert.False(ManagedOpenTypeFace.GridFitMetrics.TryCreate(Face(preparation: [0xB0, 0x8E, 0x1C]), out _));
        Assert.False(ManagedOpenTypeFace.GridFitMetrics.TryCreate(Face(preparation: [0x40, 2, 0]), out _));
        Assert.True(ManagedOpenTypeFace.GridFitMetrics.TryCreate(Face(preparation: [0x00], glyphProgram: [0x8E]), out var gridFit));
        Assert.True(ManagedOpenTypeFont.TryCreateForLinuxLayout(gridFit, 8, out var font));
        Assert.False(font.TryMeasure(" A", out float advance));
        Assert.Equal(0, advance);
        Assert.True(font.TryMeasure(" ", out advance));
        Assert.Equal(2, advance);
    }

    [Fact]
    public void LinuxHintingMovesAnActualOutlineBeforeGrayscaleRasterization()
    {
        // Set both vectors to Y, round point 3, then interpolate the untouched points around the contour.
        var face = Face(preparation: [0x00], glyphProgram: [0x00, 0xB0, 3, 0x2F, 0x30]);
        Assert.True(ManagedOpenTypeFace.GridFitMetrics.TryCreate(face, out var metrics));
        Assert.True(ManagedOpenTypeFont.TryCreateForLinuxLayout(metrics, 10, out var font));
        Assert.True(font.TryCreateLinuxHinting(10, out var hinter));
        ushort glyph = face.FindGlyph('A');
        Assert.True(hinter.TryOutline(glyph, out var hinted));
        var contour = Assert.Single(hinted.Contours);
        Assert.Equal(new[] { -1f, -1f, 7f, 7f }, contour.Select(point => point.Y));
        Assert.All(contour, point => Assert.True(point.OnCurve));

        var masks = new LinuxHintedGlyphs();
        Assert.True(masks.TryGetMask(font, glyph, 10, 0xff234f7a, out var mask));
        Assert.Equal((-1, -7), (mask.Left, mask.Top));
        var image = Assert.IsType<DecodedRaster>(mask.Image);
        Assert.Contains(Enumerable.Range(0, image.Width * image.Height), pixel => image.Pixels[pixel * 4 + 3] == 255);
        Assert.False(masks.TryGetMask(font, glyph, 8.75f, 0xff234f7a, out _));
    }

    [Fact]
    public void LinuxHintingPreservesFrozenOutlineDuringPostInterpolationLineProjection()
    {
        byte[] gridFit = [0x00, 0xB0, 3, 0x2F, 0x30, 0x31];
        byte[] projection = [0xB1, 0, 2, 0x07];
        var reference = Hint(gridFit);
        Assert.NotNull(reference);
        var projected = Hint([.. gridFit, .. projection, 0xB0, 1, 0xC9]);
        Assert.NotNull(projected);
        Assert.Equal(Assert.Single(reference.Contours), Assert.Single(projected.Contours));
        Assert.Null(Hint([.. gridFit.AsSpan(0, gridFit.Length - 1), .. projection]));
        Assert.Null(Hint([.. gridFit, .. projection, 0xB0, 0, 0x46]));
        Assert.Null(Hint([.. gridFit, 0xB1, 0, 255, 0x07]));

        static OpenTypeOutline? Hint(byte[] program)
        {
            var face = Face(preparation: [0x00], glyphProgram: program);
            Assert.True(ManagedOpenTypeFace.GridFitMetrics.TryCreate(face, out var metrics));
            Assert.True(LinuxTrueTypeHinting.TryCreate(metrics, 10, out var hinter));
            return hinter.TryOutline(face.FindGlyph('A'), out var outline) ? outline : null;
        }
    }

    [Fact]
    public void LinuxHintingRejectsUnsupportedVectorsAndTerminatingBudgetIsEnforced()
    {
        var unsupported = Face(preparation: [0x00], glyphProgram: [0x07]);
        Assert.True(ManagedOpenTypeFace.GridFitMetrics.TryCreate(unsupported, out var metrics));
        Assert.True(LinuxTrueTypeHinting.TryCreate(metrics, 10, out var hinter));
        Assert.False(hinter.TryOutline(unsupported.FindGlyph('A'), out _));

        var looping = Face(preparation: [0xB8, 0xFF, 0xFD, 0x1C]);
        Assert.True(ManagedOpenTypeFace.GridFitMetrics.TryCreate(looping, out metrics));
        Assert.False(LinuxTrueTypeHinting.TryCreate(metrics, 10, out _));
    }

    [Fact]
    public void RejectsUnsupportedFacesScalarsAndShapingWithoutReturningPartialMeasurements()
    {
        Assert.False(ManagedOpenTypeFont.TryCreate(Face("fvar"), 10, out _));
        Assert.False(ManagedOpenTypeFont.TryCreate(Face("COLR"), 10, out _));
        Assert.False(ManagedOpenTypeFont.TryCreate(Face(), float.NaN, out _));
        Assert.False(ManagedOpenTypeFont.TryCreateForWindowsLayout(Face(), 10, out _));
        Assert.True(ManagedOpenTypeFont.TryCreate(Face(), 10, out var font));
        foreach (string unsupported in new[] { "A\u0301", "A\ud800", "A\ufe0f", "Aا", "A😀", "A\t", "AB" })
        {
            Assert.False(font.TryPlace(unsupported, out var missing));
            Assert.Null(missing);
            Assert.False(font.TryMeasure(unsupported, out float advance));
            Assert.Equal(0, advance);
        }
    }

    private static ManagedOpenTypeFace Face(string? unsupportedTable = null,
        (int Ascent, int Descent, bool UseTypographicMetrics)? windowsMetrics = null,
        byte[]? preparation = null, byte[]? glyphProgram = null, int leftSideBearing = -20)
    {
        byte[] head = new byte[54], hhea = new byte[36], maxp = new byte[6], hmtx = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(12), 0x5f0f3cf5);
        Word(head, 18, 1000);
        Word(head, 50, 1);
        Word(hhea, 4, 800);
        Word(hhea, 6, -200);
        Word(hhea, 8, 100);
        Word(hhea, 34, 6);
        Word(maxp, 4, 6);
        int[] advances = [500, 620, 600, 1000, 1000, 250];
        if (preparation is not null)
        {
            Word(head, 16, 8);
            advances[1] = 687;
        }
        for (int index = 0; index < advances.Length; index++) Word(hmtx, index * 4, advances[index]);
        if (preparation is not null)
            for (int index = 0; index < advances.Length - 1; index++) Word(hmtx, index * 4 + 2, leftSideBearing);

        (int Scalar, int Glyph)[] cmapEntries = [(0x20, 5), ('A', 1), ('V', 2), ('中', 3), (0x20000, 4)];
        byte[] cmap = new byte[12 + 16 + cmapEntries.Length * 12];
        Word(cmap, 2, 1);
        Word(cmap, 4, 3);
        Word(cmap, 6, 10);
        Number(cmap, 8, 12);
        Word(cmap, 12, 12);
        Number(cmap, 16, cmap.Length - 12);
        Number(cmap, 24, cmapEntries.Length);
        for (int index = 0; index < cmapEntries.Length; index++)
        {
            int at = 28 + index * 12;
            Number(cmap, at, cmapEntries[index].Scalar);
            Number(cmap, at + 4, cmapEntries[index].Scalar);
            Number(cmap, at + 8, cmapEntries[index].Glyph);
        }
        var letter = RectangleGlyph(-20, -90, 600, 710);
        if (glyphProgram is not null)
        {
            letter = [.. letter.AsSpan(0, 14), .. glyphProgram, .. letter.AsSpan(14)];
            Word(letter, 12, glyphProgram.Length);
        }
        var glyf = Enumerable.Range(0, 5).SelectMany(_ => letter).ToArray();
        byte[] loca = new byte[28];
        for (int glyph = 0; glyph <= 6; glyph++) Number(loca, glyph * 4, Math.Min(glyph, 5) * letter.Length);

        var parts = new (string Tag, byte[] Content)[]
        {
            ("head", head), ("hhea", hhea), ("maxp", maxp), ("hmtx", hmtx),
            ("cmap", cmap), ("glyf", glyf), ("loca", loca)
        }.ToList();
        if (unsupportedTable is not null) parts.Add((unsupportedTable, [0]));
        if (preparation is not null) parts.Add(("prep", preparation));
        if (windowsMetrics is { } windows)
        {
            byte[] os2 = new byte[78];
            Word(os2, 62, windows.UseTypographicMetrics ? 0x80 : 0);
            Word(os2, 68, 760);
            Word(os2, 70, -160);
            Word(os2, 72, 55);
            Word(os2, 74, windows.Ascent);
            Word(os2, 76, windows.Descent);
            parts.Add(("OS/2", os2));
        }
        int offset = 12 + parts.Count * 16;
        var bytes = new byte[offset + parts.Sum(part => part.Content.Length)];
        Number(bytes, 0, 0x00010000);
        Word(bytes, 4, parts.Count);
        for (int index = 0; index < parts.Count; index++)
        {
            var (tag, content) = parts[index];
            int record = 12 + index * 16;
            System.Text.Encoding.ASCII.GetBytes(tag).CopyTo(bytes, record);
            Number(bytes, record + 8, offset);
            Number(bytes, record + 12, content.Length);
            content.CopyTo(bytes, offset);
            offset += content.Length;
        }
        Assert.True(ManagedOpenTypeFace.TryOpen(bytes, 0, out var face));
        return face;

        static byte[] RectangleGlyph(int xMin, int yMin, int xMax, int yMax)
        {
            var bytes = new byte[34];
            Word(bytes, 0, 1);
            Word(bytes, 2, xMin); Word(bytes, 4, yMin); Word(bytes, 6, xMax); Word(bytes, 8, yMax);
            Word(bytes, 10, 3);
            bytes.AsSpan(14, 4).Fill(1);
            Word(bytes, 18, xMin); Word(bytes, 20, xMax - xMin); Word(bytes, 24, xMin - xMax);
            Word(bytes, 26, yMin); Word(bytes, 30, yMax - yMin);
            return bytes;
        }

        static void Word(Span<byte> bytes, int offset, int value) =>
            BinaryPrimitives.WriteUInt16BigEndian(bytes[offset..], unchecked((ushort)value));
        static void Number(Span<byte> bytes, int offset, int value) =>
            BinaryPrimitives.WriteUInt32BigEndian(bytes[offset..], (uint)value);
    }
}
