using System.Diagnostics.CodeAnalysis;

namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeFace
{
    internal bool TryReadSimpleHintProgram(ushort glyph, int maximumPoints, out ReadOnlySpan<byte> program,
        [NotNullWhen(true)] out OpenTypeOutline? outline)
    {
        program = default;
        outline = null;
        if (!TryGetGlyphData(glyph, out var data)) return false;
        if (!data.IsEmpty)
        {
            if (data.Length < 10) return false;
            int count = I16(data, 0);
            if (count < 0) return false;
            if (count > 0 || data.Length > 10)
            {
                int offset = 10 + 2 * count;
                if (!Fits(data, offset, 2) || !Fits(data, offset + 2, U16(data, offset))) return false;
                if (count > 0 && U16(data, offset - 2) >= maximumPoints) return false;
                program = data.Slice(offset + 2, U16(data, offset));
            }
        }
        return TryReadOutline(glyph, out outline);
    }
}
