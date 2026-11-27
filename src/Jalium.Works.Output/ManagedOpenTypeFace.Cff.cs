using System.Diagnostics.CodeAnalysis;

namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeFace
{
    private const uint CffTag = 0x43464620;
    private readonly Dictionary<ushort, CffGlyph?>? _cffGlyphs;
    private CffFont? _cffFont;
    private int _cffSegments;
    private bool _checkedCff;

    internal bool CanReadCffOutlines => _cffGlyphs is not null;
    internal bool HasScalableOutlines => CanReadOutlines || CanReadCffOutlines;

    internal bool TryReadCffGlyph(ushort glyph, [NotNullWhen(true)] out CffGlyph? result)
    {
        result = null;
        if (_cffGlyphs is null || glyph >= GlyphCount) return false;
        lock (_cffGlyphs)
        {
            if (_cffGlyphs.TryGetValue(glyph, out result)) return result is not null;
            try
            {
                if (!_checkedCff)
                {
                    _checkedCff = true;
                    var font = new CffFont(GetTable(CffTag), cidKeyed: null, new(default, maximumSteps: 8_000_000));
                    if (font.GlyphCount == GlyphCount) _cffFont = font;
                }
                if (_cffFont is null) return false;
                var outline = _cffFont.ReadGlyph(glyph);
                if (outline.Path.Length <= 1_500_000 - _cffSegments)
                {
                    _cffSegments += outline.Path.Length;
                    result = outline;
                }
            }
            catch (InvalidDataException) { }
            _cffGlyphs.Add(glyph, result);
            return result is not null;
        }
    }

    private OpenTypeBounds? ReadCffBounds(ushort glyph)
    {
        if (!TryReadCffGlyph(glyph, out var outline) || outline.Bounds is not { } bounds) return null;
        double left = Math.Floor(bounds.Left * UnitsPerEm), right = Math.Ceiling(bounds.Right * UnitsPerEm);
        double bottom = Math.Floor(bounds.Bottom * UnitsPerEm), top = Math.Ceiling(bounds.Top * UnitsPerEm);
        return left < short.MinValue || right > short.MaxValue || bottom < short.MinValue || top > short.MaxValue
            ? null : new((short)left, (short)bottom, (short)right, (short)top);
    }
}
