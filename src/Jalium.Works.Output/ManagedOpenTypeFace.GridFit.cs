using System.Diagnostics.CodeAnalysis;

namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeFace
{
    /// <summary>Describes fixed-size horizontal metrics for a static TrueType face in grayscale compatibility mode.</summary>
    internal sealed class GridFitMetrics
    {
        private const int MaximumProgramBytes = 32 * 1024, MaximumGlyphProgramBytes = 4 * 1024;
        private readonly ManagedOpenTypeFace _face;
        private readonly Dictionary<ushort, (int Left, int Right)> _phantoms = [];

        private GridFitMetrics(ManagedOpenTypeFace face) => _face = face;

        internal ManagedOpenTypeFace Face => _face;

        internal static bool TryCreate(ManagedOpenTypeFace face, [NotNullWhen(true)] out GridFitMetrics? metrics)
        {
            metrics = null;
            const uint FontProgram = 0x6670676D, Preparation = 0x70726570;
            const int UseIntegerPpem = 1 << 3;
            var program = face.GetTable(FontProgram).Span;
            var preparation = face.GetTable(Preparation).Span;
            // The compatibility advance comes from the native TrueType program. An instructionless face
            // can be selected for auto-hinting. Bitmap and other unsupported tables are checked by the font.
            if (!face.CanReadOutlines || face.IsVariable || (U16(face.GetTable(HeadTag).Span, 16) & UseIntegerPpem) == 0 ||
                program.IsEmpty && preparation.IsEmpty || !PreservesPhantoms(program, MaximumProgramBytes) ||
                !PreservesPhantoms(preparation, MaximumProgramBytes)) return false;
            metrics = new(face);
            return true;
        }

        internal static int PixelsPerEm(float points) => ((int)(points * 64) + 32) >> 6;

        internal int ScaleForPpem(int ppem) => (int)(((long)ppem * (64 << 16) + Face.UnitsPerEm / 2) / Face.UnitsPerEm);

        internal bool TryAdvance(ushort glyph, int scale, out float advance)
        {
            advance = 0;
            if (!TryGetPhantoms(glyph, out var points)) return false;
            // Scale each phantom to 26.6 before rounding their distance to a layout pixel. Rounding
            // the unscaled advance straight to a pixel changes widths just below half-pixel boundaries.
            int left = FixedMultiply(points.Left, scale), right = FixedMultiply(points.Right, scale);
            advance = (right - left + 32) >> 6;
            return true;
        }

        internal bool HasNaturalOutlineOrigin(ushort glyph) => TryGetOutlineOrigin(glyph, out int origin) && origin == 0;

        internal bool TryGetOutlineOrigin(ushort glyph, out int origin)
        {
            bool found = TryGetPhantoms(glyph, out var points);
            origin = points.Left;
            return found;
        }

        private bool TryGetPhantoms(ushort glyph, out (int Left, int Right) points)
        {
            lock (_phantoms)
            {
                if (_phantoms.TryGetValue(glyph, out points)) return true;
                Span<ushort> ancestors = stackalloc ushort[24];
                int componentsRemaining = 512;
                if (!TryReadPhantoms(glyph, ancestors, 0, ref componentsRemaining, out points)) return false;
                if (_phantoms.Count < 8192) _phantoms.Add(glyph, points);
                return true;
            }
        }

        private static int FixedMultiply(int value, int scale) =>
            Math.Sign(value) * (int)(((long)Math.Abs(value) * scale + 0x8000) >> 16);

        private bool TryReadPhantoms(ushort glyph, Span<ushort> ancestors, int depth, ref int componentsRemaining,
            out (int Left, int Right) phantoms)
        {
            phantoms = default;
            if (depth == ancestors.Length || componentsRemaining-- <= 0 || ancestors[..depth].Contains(glyph) ||
                !_face.TryGetGlyphData(glyph, out var data) || !data.IsEmpty && data.Length < 10) return false;
            int contourCount = data.IsEmpty ? 0 : I16(data, 0);
            int left = (data.IsEmpty ? 0 : I16(data, 2)) - _face.GetLeftSideBearing(glyph);
            phantoms = (left, left + _face.GetAdvance(glyph));
            if (data.IsEmpty || contourCount == 0 && data.Length == 10) return true;
            if (contourCount >= 0) return ReadGlyphProgram(data, 10 + 2 * contourCount);
            if (contourCount != -1) return false;

            const int Wide = 0x0001, Scale = 0x0008, More = 0x0020, AxisScales = 0x0040, Matrix = 0x0080,
                Instructions = 0x0100, UseComponentMetrics = 0x0200, Reserved = 0xE010;
            ancestors[depth] = glyph;
            int flags, offset = 10;
            bool hasInstructions = false, inheritedMetrics = false;
            do
            {
                if (!Fits(data, offset, 4)) return false;
                flags = U16(data, offset);
                ushort component = U16(data, offset + 2);
                int transformLength = (flags & (Scale | AxisScales | Matrix)) switch
                {
                    0 => 0, Scale => 2, AxisScales => 4, Matrix => 8, _ => -1
                };
                int componentLength = ((flags & Wide) != 0 ? 8 : 6) + transformLength;
                if ((flags & Reserved) != 0 || transformLength < 0 || !Fits(data, offset, componentLength) ||
                    !TryReadPhantoms(component, ancestors, depth + 1, ref componentsRemaining, out var componentPhantoms)) return false;
                if ((flags & UseComponentMetrics) != 0)
                {
                    if (inheritedMetrics || transformLength != 0) return false;
                    phantoms = componentPhantoms;
                    inheritedMetrics = true;
                }
                hasInstructions |= (flags & Instructions) != 0;
                offset += componentLength;
            } while ((flags & More) != 0);
            return !hasInstructions || (flags & Instructions) != 0 && ReadGlyphProgram(data, offset);
        }

        private static bool ReadGlyphProgram(ReadOnlySpan<byte> data, int offset) => Fits(data, offset, 2) &&
            Fits(data, offset + 2, U16(data, offset)) &&
            PreservesPhantoms(data.Slice(offset + 2, U16(data, offset)), MaximumGlyphProgramBytes);

        private static bool PreservesPhantoms(ReadOnlySpan<byte> program, int maximumBytes)
        {
            if (program.Length > maximumBytes) return false;
            // INSTCTRL can opt out of compatibility. A relative jump can address push data, so
            // only ignore this byte inside operands when all instruction offsets are statically decoded.
            const byte InstructionControl = 0x8E;
            bool containsControlByte = program.Contains(InstructionControl);
            int position = 0;
            while (position < program.Length)
            {
                byte code = program[position++];
                if (code == InstructionControl || containsControlByte && code is 0x1C or 0x78 or 0x79) return false;
                int count = code switch
                {
                    0x40 or 0x41 => position < program.Length ? program[position++] * (code == 0x40 ? 1 : 2) : -1,
                    >= 0xB0 and <= 0xB7 => code - 0xAF,
                    >= 0xB8 and <= 0xBF => 2 * (code - 0xB7),
                    _ => 0
                };
                if (count < 0 || !Fits(program, position, count)) return false;
                position += count;
            }
            return true;
        }
    }
}
