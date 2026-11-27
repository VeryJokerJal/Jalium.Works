using System.Text;

namespace Jalium.Works.Output;

internal sealed record NativePdfSimpleFont(int FirstCode, double[] Widths, NativePdfEmbeddedFontGeometry? Geometry,
    NativePdfBox?[]? StandardBounds, int ResourceOffset = 0)
{
    internal double Width(byte code)
    {
        int index = code - FirstCode;
        return index >= 0 && index < Widths.Length && Widths[index] >= 0 ? Widths[index] : throw NativePdfStructure.Invalid();
    }

    internal NativePdfTextGlyph Place(byte code, string value, double width, double points, double size, NativePdfTextMatrix matrix)
    {
        if (Geometry is { } embedded) return embedded.Place(code, value, width, points, size, matrix);
        if (StandardBounds?[code] is not { } bounds) throw NativePdfStructure.Invalid();
        NativePdfBox? ink = null;
        if (!string.IsNullOrWhiteSpace(value))
        {
            double scale = points / 1000d;
            // The AFMs specify a Euro advance but no glyph box. The compatibility
            // rectangle spans that advance and one em above the baseline.
            var (left, bottom, right, top) = bounds == default && value == "€"
                ? (0d, 0d, width, points)
                : (bounds.Left * scale, bounds.Bottom * scale, bounds.Right * scale, bounds.Top * scale);
            if (right <= left || top <= bottom) throw NativePdfStructure.Invalid();
            ink = NativePdfTextMatrix.Enclose(matrix.Point(left, bottom), matrix.Point(right, bottom),
                matrix.Point(right, top), matrix.Point(left, top));
        }
        return new(value, matrix.Point(0, 0), matrix.Point(width, 0), size, ink, ResourceOffset);
    }

    internal static Dictionary<ushort, string> WinAnsi()
    {
        // Undefined WinAnsi slots are deliberately outside this reader's profile.
        const string extensions = "€\0‚ƒ„…†‡ˆ‰Š‹Œ\0Ž\0\0‘’“”•–—˜™š›œ\0žŸ";
        var encoding = new Dictionary<ushort, string>(256);
        for (ushort code = 32; code < 256; code++)
        {
            char value = code switch
            {
                127 => '\0',
                >= 128 and < 160 => extensions[code - 128],
                160 => ' ',
                173 => '-',
                _ => (char)code
            };
            if (value != '\0') encoding.Add(code, value.ToString());
        }
        return encoding;
    }

    internal static Dictionary<ushort, string> StandardLatin()
    {
        // ISO 32000-1, Annex D.2. Undefined slots remain unmapped.
        var encoding = LatinAscii();
        encoding[0x27] = "’";
        encoding[0x60] = "‘";
        AddCodes(encoding, 0xa1, "¡¢£⁄¥ƒ§¤'“«‹›ﬁﬂ");
        AddCodes(encoding, 0xb0, "\0–†‡·\0¶•‚„”»…‰\0¿");
        AddCodes(encoding, 0xc0, "\0`´ˆ˜¯˘˙¨\0˚¸\0˝˛ˇ—");
        AddCodes(encoding, 0xe1, "Æ\0ª\0\0\0\0ŁØŒº");
        AddCodes(encoding, 0xf1, "æ\0\0\0ı\0\0łøœß");
        return encoding;
    }

    internal static Dictionary<ushort, string> MacRoman()
    {
        // PDF MacRoman omits the Mac OS extensions and maps 0xdb to currency.
        var encoding = LatinAscii();
        AddCodes(encoding, 0x80, "ÄÅÇÉÑÖÜáàâäãåçéè");
        AddCodes(encoding, 0x90, "êëíìîïñóòôöõúùûü");
        AddCodes(encoding, 0xa0, "†°¢£§•¶ß®©™´¨\0ÆØ");
        AddCodes(encoding, 0xb0, "\0±\0\0¥µ\0\0\0\0\0ªº\0æø");
        AddCodes(encoding, 0xc0, "¿¡¬\0ƒ\0\0«»… ÀÃÕŒœ");
        AddCodes(encoding, 0xd0, "–—“”‘’÷\0ÿŸ⁄¤‹›ﬁﬂ");
        AddCodes(encoding, 0xe0, "‡·‚„‰ÂÊÁËÈÍÎÏÌÓÔ");
        AddCodes(encoding, 0xf0, "\0ÒÚÛÙıˆ˜¯˘˙˚¸˝˛ˇ");
        return encoding;
    }

    internal static string? LatinGlyphName(string name)
    {
        if (name.Length == 1 && char.IsAsciiLetter(name[0])) return name;
        return name switch
        {
            "zero" => "0", "one" => "1", "two" => "2", "three" => "3", "four" => "4",
            "five" => "5", "six" => "6", "seven" => "7", "eight" => "8", "nine" => "9",
            "space" => " ", "Euro" => "€", "currency" => "¤",
            "ampersand" => "&", "hyphen" => "-", "endash" => "–", "emdash" => "—", "bullet" => "•",
            "quotesingle" => "'", "quoteleft" => "‘", "quoteright" => "’",
            "quotedbl" => "\"", "quotedblleft" => "“", "quotedblright" => "”",
            "guillemotleft" => "«", "guillemotright" => "»", "guilsinglleft" => "‹", "guilsinglright" => "›",
            "fi" => "ﬁ", "fl" => "ﬂ", "fraction" => "⁄", "ellipsis" => "…",
            "AE" => "Æ", "ae" => "æ", "OE" => "Œ", "oe" => "œ", "Oslash" => "Ø", "oslash" => "ø",
            "Lslash" => "Ł", "lslash" => "ł", "germandbls" => "ß", "dotlessi" => "ı",
            _ => AccentedLetter(name)
        };

        static string? AccentedLetter(string name)
        {
            if (name.Length < 2 || !char.IsAsciiLetter(name[0])) return null;
            // The supported Latin encodings have a fixed repertoire, even under invariant globalization.
            ReadOnlySpan<char> pairs = name.AsSpan(1) switch
            {
                "grave" => "AÀEÈIÌOÒUÙaàeèiìoòuù",
                "acute" => "AÁEÉIÍOÓUÚYÝaáeéiíoóuúyý",
                "circumflex" => "AÂEÊIÎOÔUÛaâeêiîoôuû",
                "tilde" => "AÃNÑOÕaãnñoõ",
                "dieresis" => "AÄEËIÏOÖUÜYŸaäeëiïoöuüyÿ",
                "ring" => "AÅaå",
                "caron" => "SŠZŽsšzž",
                "cedilla" => "CÇcç",
                _ => []
            };
            for (int index = 0; index < pairs.Length; index += 2)
                if (pairs[index] == name[0]) return pairs[index + 1].ToString();
            return null;
        }
    }

    private static Dictionary<ushort, string> LatinAscii()
    {
        var encoding = new Dictionary<ushort, string>(224);
        for (ushort code = 32; code <= 126; code++)
            encoding.Add(code, ((char)code).ToString());
        return encoding;
    }

    private static void AddCodes(Dictionary<ushort, string> encoding, ushort start, string values)
    {
        foreach (char value in values)
        {
            if (value != '\0') encoding.Add(start, value.ToString());
            start++;
        }
    }
}

internal sealed class NativePdfSimpleFontGeometry(ManagedOpenTypeFace face, ushort[] glyphs, int resourceOffset)
    : NativePdfEmbeddedFontGeometry(resourceOffset)
{
    internal override NativePdfTextGlyph Place(ushort code, string value, double width, double points, double size, NativePdfTextMatrix matrix)
    {
        ushort glyph = glyphs[code];
        if (glyph == 0) throw NativePdfStructure.Invalid();
        return NativePdfTextFontGeometry.PlaceGlyph(face, glyph, value, width, points, size, matrix, ResourceOffset);
    }
}

internal sealed partial class ManagedOpenTypeFace
{
    internal ushort[] ReadPdfMacRomanSymbolGlyphs()
    {
        // The PDF codes index the symbolic subset directly. ToUnicode supplies the
        // text independently of the one-byte Macintosh cmap used for glyph selection.
        var table = GetTable(CmapTag);
        var data = table.Span;
        if (data.Length < 14 || U16(data, 0) != 0 || U16(data, 2) != 1 || U16(data, 4) != 1 ||
            U16(data, 6) != 0 || U32(data, 8) != 12)
            throw NativePdfStructure.Invalid();
        int budget = 256;
        var cmap = Cmap.Read(table[12..], ref budget);
        if (cmap.Format != 0) throw NativePdfStructure.Invalid();
        var glyphs = new ushort[256];
        for (int code = 0; code < glyphs.Length; code++)
        {
            uint glyph = cmap.Lookup(code);
            if (glyph >= GlyphCount) throw NativePdfStructure.Invalid();
            glyphs[code] = (ushort)glyph;
        }
        return glyphs;
    }

    internal ushort[] ReadWindowsBmpGlyphs(Dictionary<ushort, string> encoding)
    {
        var table = GetTable(CmapTag);
        var data = table.Span;
        if (data.Length < 4) throw NativePdfStructure.Invalid();
        int count = U16(data, 2), windowsOffset = -1;
        for (int index = 0; index < count; index++)
        {
            int entry = 4 + index * 8;
            if (U16(data, entry) != 3 || U16(data, entry + 2) != 1) continue;
            uint offset = U32(data, entry + 4);
            if (offset > int.MaxValue || !Fits(data, (int)offset, 2) || windowsOffset >= 0 && offset != windowsOffset)
                throw NativePdfStructure.Invalid();
            windowsOffset = (int)offset;
        }
        if (windowsOffset < 0) throw NativePdfStructure.Invalid();
        int budget = 64_000;
        var cmap = Cmap.Read(table[windowsOffset..], ref budget);
        if (cmap.Format != 4) throw NativePdfStructure.Invalid();
        var glyphs = new ushort[256];
        foreach (var entry in encoding)
        {
            uint glyph = cmap.Lookup(entry.Value[0]);
            if (glyph < GlyphCount) glyphs[entry.Key] = (ushort)glyph;
        }
        return glyphs;
    }
}

internal sealed class NativePdfHorizontalText
{
    private readonly StringBuilder _text = new();
    private NativePdfTextGlyph? _previous, _lastNonWhitespace;
    private bool _addedSpace;

    internal void Add(NativePdfTextGlyph glyph, int characterLimit)
    {
        if (_text.Length > characterLimit - glyph.Value.Length - 2) throw NativePdfStructure.Invalid();
        if (glyph.Value == " " && !_addedSpace)
        {
            if (_previous is { } previousSpace && ChangesLine(previousSpace, glyph)) return;
            _text.Append(' ');
            _previous = glyph;
            _addedSpace = true;
            return;
        }

        _addedSpace = false;
        if (_previous is { } previous && glyph.Value != " ")
        {
            if (_lastNonWhitespace is { } last && ChangesLine(last, glyph))
            {
                if (previous.Value == " ") _text.Length--;
                _text.AppendLine();
                _addedSpace = true;
            }
            else if (previous.Value != " " && glyph.Start.X - previous.End.X > .27 * previous.PointSize - .05 * previous.PointSize)
            {
                _text.Append(' ');
                _addedSpace = true;
            }
        }
        _text.Append(glyph.Value);
        _previous = glyph;
        if (!string.IsNullOrWhiteSpace(glyph.Value)) _lastNonWhitespace = glyph;
    }

    internal string Read() => _text.ToString();

    private static bool ChangesLine(NativePdfTextGlyph previous, NativePdfTextGlyph current) =>
        Math.Abs(previous.Start.Y - current.Start.Y) > .9 * Math.Min(Math.Round(previous.PointSize), Math.Round(current.PointSize));
}
