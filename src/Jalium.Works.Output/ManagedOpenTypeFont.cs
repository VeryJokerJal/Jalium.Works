using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Jalium.Works.Output;

/// <summary>Vertical line metrics in points, with a top-down page coordinate system.</summary>
internal readonly record struct OpenTypeTextMetrics(float Ascent, float Descent, float Leading);

/// <summary>Unhinted ink bounds in points relative to the text run's baseline and origin.</summary>
internal readonly record struct OpenTypeTextBounds(float Left, float Top, float Right, float Bottom)
{
    internal float Width => Right - Left;
    internal float Height => Bottom - Top;
    internal bool IsEmpty => Width <= 0 || Height <= 0;
}

internal readonly record struct OpenTypeGlyphPlacement(ushort Id, float X, float Advance, int OffsetUtf16, int LengthUtf16, int Scalar);
internal sealed record OpenTypeGlyphRun(OpenTypeGlyphPlacement[] Glyphs, float Advance);

/// <summary>Nominal horizontal advances, baseline metrics and scalar placements for one fixed OpenType face and size.</summary>
internal sealed class ManagedOpenTypeFont
{
    private const uint Os2Tag = 0x4F532F32;
    private const int MaximumRunLength = 65_536;
    private const float MaximumPoints = 4_096;
    private readonly float _scale;
    private readonly ManagedOpenTypeFace.GridFitMetrics? _gridFit;
    private readonly int _gridFitScale;
    private readonly bool _snapAdvances;

    private ManagedOpenTypeFont(ManagedOpenTypeFace face, float points, int ascent, int descent, int lineGap,
        ManagedOpenTypeFace.GridFitMetrics? gridFit, bool snapAdvances, bool permitsSubstitution)
    {
        Face = face;
        Points = points;
        _scale = points / face.UnitsPerEm;
        _gridFit = gridFit;
        _snapAdvances = snapAdvances;
        PermitsSubstitution = permitsSubstitution;
        _gridFitScale = gridFit?.ScaleForPpem(ManagedOpenTypeFace.GridFitMetrics.PixelsPerEm(points)) ?? 0;
        Metrics = new(-ascent * _scale, -descent * _scale, lineGap * _scale);
    }

    internal ManagedOpenTypeFace Face { get; }
    internal float Points { get; }
    internal bool PermitsSubstitution { get; }
    internal OpenTypeTextMetrics Metrics { get; }
    internal bool HasInkBounds => (_gridFit is null || PermitsSubstitution) && Face.HasScalableOutlines;
    internal Matrix3x2 PlaceOutline(ushort glyph, float left, float baseline)
    {
        if (OperatingSystem.IsLinux() && Face.CanReadOutlines)
        {
            if (_gridFit?.TryGetOutlineOrigin(glyph, out int origin) == true)
                left -= origin * _scale;
            else if (Face.GetGlyphBounds(glyph) is { } bounds)
                left -= (bounds.XMin - Face.GetLeftSideBearing(glyph)) * _scale;
        }
        return Matrix3x2.CreateScale(_scale, -_scale) * Matrix3x2.CreateTranslation(left, baseline);
    }

    internal bool TryCreateLinuxHinting(float effectiveEm, [NotNullWhen(true)] out LinuxTrueTypeHinting? hinting)
    {
        hinting = null;
        return _gridFit is not null && LinuxTrueTypeHinting.TryCreate(_gridFit, effectiveEm, out hinting);
    }

    internal static bool TryCreate(ManagedOpenTypeFace face, float points, [NotNullWhen(true)] out ManagedOpenTypeFont? font)
    {
        ArgumentNullException.ThrowIfNull(face);
        return TryCreate(face, points, face.Ascent, face.Descent, face.LineGap, out font);
    }

    /// <summary>Uses the Windows line metrics and design advances of a static outline font.</summary>
    internal static bool TryCreateForWindowsLayout(ManagedOpenTypeFace face, float points,
        [NotNullWhen(true)] out ManagedOpenTypeFont? font, bool permitsSubstitution = false)
    {
        ArgumentNullException.ThrowIfNull(face);
        font = null;
        var os2 = face.GetTable(Os2Tag).Span;
        if (!face.HasScalableOutlines || os2.Length < 78) return false;

        const ushort useTypographicMetrics = 0x80;
        if ((BinaryPrimitives.ReadUInt16BigEndian(os2[62..]) & useTypographicMetrics) != 0)
            return TryCreate(face, points, face.Ascent, face.Descent, face.LineGap, out font, permitsSubstitution: permitsSubstitution);

        int windowsAscent = BinaryPrimitives.ReadUInt16BigEndian(os2[74..]);
        int windowsDescent = BinaryPrimitives.ReadUInt16BigEndian(os2[76..]);
        if (windowsDescent > short.MaxValue || face.HheaAscent <= 0 || face.HheaDescent > 0) return false;

        // Windows uses the OS/2 ascent and descent with any remaining external leading from hhea.
        int lineHeight = face.HheaAscent - face.HheaDescent + face.HheaLineGap;
        int leading = Math.Max(0, lineHeight - windowsAscent - windowsDescent);
        return TryCreate(face, points, windowsAscent, -windowsDescent, leading, out font, permitsSubstitution: permitsSubstitution);
    }

    internal static bool TryCreateForLinuxLayout(ManagedOpenTypeFace.GridFitMetrics gridFit, float points,
        [NotNullWhen(true)] out ManagedOpenTypeFont? font)
    {
        font = null;
        // The previous fixed-page scaler disables grid fitting for large display sizes.
        if (points is < 1 or > 256) return false;
        var face = gridFit.Face;
        return TryCreate(face, points, face.Ascent, face.Descent, face.LineGap, out font, gridFit);
    }

    internal static bool TryCreateForLinuxCffLayout(ManagedOpenTypeFace face, float points,
        [NotNullWhen(true)] out ManagedOpenTypeFont? font) =>
        TryCreate(face, points, face.Ascent, face.Descent, face.LineGap, out font, snapAdvances: points is >= 1 and <= 256);

    internal static bool TryCreateForFixedPage(ManagedOpenTypeFace face, float points, ManagedOpenTypeFace.GridFitMetrics? gridFit,
        [NotNullWhen(true)] out ManagedOpenTypeFont? font)
    {
        if (OperatingSystem.IsWindows() && TryCreateForWindowsLayout(face, points, out font, permitsSubstitution: true))
            return true;
        bool snap = OperatingSystem.IsLinux() && points is >= 1 and <= 256;
        return TryCreate(face, points, face.Ascent, face.Descent, face.LineGap, out font, snap ? gridFit : null,
            snapAdvances: snap, permitsSubstitution: true);
    }

    private static bool TryCreate(ManagedOpenTypeFace face, float points, int ascent, int descent, int lineGap,
        [NotNullWhen(true)] out ManagedOpenTypeFont? font, ManagedOpenTypeFace.GridFitMetrics? gridFit = null,
        bool snapAdvances = false, bool permitsSubstitution = false)
    {
        font = null;
        if (!float.IsFinite(points) || points is <= 0 or > MaximumPoints ||
            ascent <= 0 || descent > 0 || face.IsVariable || (!permitsSubstitution && face.TableTags.Any(IsUnsupportedTable))) return false;
        font = new(face, points, ascent, descent, lineGap, gridFit, snapAdvances, permitsSubstitution);
        return true;
    }

    internal bool TryMeasure(ReadOnlySpan<char> text, out float advance) =>
        Layout(text, default, place: false, measureInk: false, out _, out advance, out _);

    /// <summary>Measures outline ink. Shape hinting and raster pixel expansion are outside these bounds.</summary>
    internal bool TryMeasure(ReadOnlySpan<char> text, out float advance, out OpenTypeTextBounds bounds) =>
        Layout(text, default, place: false, measureInk: true, out _, out advance, out bounds);

    /// <summary>Returns one glyph for each supported Unicode scalar, preserving its UTF-16 source cluster.</summary>
    internal bool TryPlace(ReadOnlySpan<char> text, [NotNullWhen(true)] out OpenTypeGlyphRun? run)
    {
        run = null;
        if (text.Length > MaximumRunLength) return false;
        var glyphs = text.IsEmpty ? [] : GC.AllocateUninitializedArray<OpenTypeGlyphPlacement>(text.Length);
        if (!Layout(text, glyphs, place: true, measureInk: false, out int used, out float advance, out _)) return false;
        if (used != glyphs.Length) Array.Resize(ref glyphs, used);
        run = new(glyphs, advance);
        return true;
    }

    private bool Layout(ReadOnlySpan<char> text, Span<OpenTypeGlyphPlacement> placements, bool place, bool measureInk,
        out int count, out float advance, out OpenTypeTextBounds bounds)
    {
        count = 0;
        advance = 0;
        bounds = default;
        if (text.Length > MaximumRunLength) return false;
        float cursor = 0, left = 0, top = 0, right = 0, bottom = 0;
        bool hasInk = false;
        int glyphCount = 0;
        for (int offset = 0; offset < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text[offset..], out var rune, out int length) != OperationStatus.Done) return false;
            if (PermitsSubstitution && IsNonPrintingScalar(rune))
            {
                offset += length;
                continue;
            }
            ushort glyph = Face.FindGlyph(rune.Value);
            if (!PermitsSubstitution && (!SupportsScalar(rune) || glyph == 0)) return false;
            if (_gridFit?.TryAdvance(glyph, _gridFitScale, out float width) != true)
            {
                if (_gridFit is not null && !PermitsSubstitution) return false;
                width = Face.GetAdvance(glyph) * _scale;
                // Preserve whole-point advances for the normal range of Linux document sizes.
                if (_snapAdvances) width = MathF.Round(width, MidpointRounding.AwayFromZero);
            }
            if (place) placements[glyphCount] = new(glyph, cursor, width, offset, length, rune.Value);
            if (measureInk)
            {
                if (!HasInkBounds && !Rune.IsWhiteSpace(rune)) return false;
                if (Face.GetGlyphBounds(glyph) is { } box)
                {
                    float firstX = cursor + box.XMin * _scale, lastX = cursor + box.XMax * _scale;
                    float firstY = -box.YMax * _scale, lastY = -box.YMin * _scale;
                    if (firstX < lastX && firstY < lastY)
                    {
                        left = hasInk ? Math.Min(left, firstX) : firstX;
                        right = hasInk ? Math.Max(right, lastX) : lastX;
                        top = hasInk ? Math.Min(top, firstY) : firstY;
                        bottom = hasInk ? Math.Max(bottom, lastY) : lastY;
                        hasInk = true;
                    }
                }
            }
            cursor += width;
            glyphCount++;
            offset += length;
        }
        count = glyphCount;
        advance = cursor;
        bounds = new(left, top, right, bottom);
        return true;
    }

    internal static bool IsNonPrintingScalar(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format ||
        rune.Value is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF;

    private static bool SupportsScalar(Rune rune)
    {
        int scalar = rune.Value;
        if (scalar is >= 0x20 and <= 0x7e) return true;
        bool block = scalar is >= 0x00a0 and <= 0x024f or >= 0x1e00 and <= 0x1eff or >= 0x2c60 and <= 0x2c7f or
            >= 0xa720 and <= 0xa7ff or >= 0xab30 and <= 0xab6f or >= 0xfb00 and <= 0xfb06 or
            >= 0x2000 and <= 0x206f or >= 0x20a0 and <= 0x20cf or >= 0x2200 and <= 0x22ff or
            >= 0x2e80 and <= 0x30ff or >= 0x3100 and <= 0x312f or >= 0x31a0 and <= 0x31ff or
            >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff or >= 0xac00 and <= 0xd7a3 or
            >= 0xf900 and <= 0xfaff or >= 0xfe10 and <= 0xfe1f or >= 0xfe30 and <= 0xfe4f or
            >= 0xff00 and <= 0xffef or >= 0x20000 and <= 0x323af or >= 0x1b000 and <= 0x1b16f;
        if (!block || scalar is 0xff9e or 0xff9f) return false;
        return Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or
            UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
    }

    private static bool IsUnsupportedTable(uint tag) => tag is
        0x66766172 or // fvar
        0x67766172 or // gvar
        0x48564152 or // HVAR
        0x4d564152 or // MVAR
        0x43464632 or // CFF2
        0x434f4c52 or // COLR
        0x43424454 or // CBDT
        0x43424c43 or // CBLC
        0x45424454 or // EBDT
        0x45424c43 or // EBLC
        0x73626978 or // sbix
        0x53564720;   // SVG
}
