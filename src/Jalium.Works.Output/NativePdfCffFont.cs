namespace Jalium.Works.Output;

internal sealed class NativePdfCffGeometry(CffFont font, ushort[]? glyphs, int resourceOffset)
    : NativePdfEmbeddedFontGeometry(resourceOffset)
{
    internal override NativePdfTextGlyph Place(ushort code, string value, double width, double points, double size,
        NativePdfTextMatrix matrix)
    {
        ushort glyph = glyphs is null ? font.GlyphForCid(code) : glyphs[code];
        return PlaceGlyph(font, glyph, value, width, points, size, matrix, ResourceOffset);
    }

    internal static NativePdfTextGlyph PlaceGlyph(CffFont font, ushort glyph, string value, double width,
        double points, double size, NativePdfTextMatrix matrix, int resourceOffset, bool allowEmptyInk = false)
    {
        if (glyph == 0) throw NativePdfStructure.Invalid();
        NativePdfBox? ink = null;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (font.GetBounds(glyph) is { } bounds)
                ink = NativePdfTextMatrix.Enclose(matrix.Point(bounds.Left * points, bounds.Bottom * points),
                    matrix.Point(bounds.Right * points, bounds.Bottom * points),
                    matrix.Point(bounds.Right * points, bounds.Top * points),
                    matrix.Point(bounds.Left * points, bounds.Top * points));
            else if (!allowEmptyInk) throw NativePdfStructure.Invalid();
        }
        return new(value, matrix.Point(0, 0), matrix.Point(width, 0), size, ink, resourceOffset);
    }
}

internal sealed partial class NativePdfStructure
{
    private NativePdfTextFont ReadCffSimpleTextFont(Dictionary<string, NativePdfValueRange> font,
        Dictionary<string, NativePdfValueRange> descriptor, bool withGeometry, int resourceOffset)
    {
        CffFont? embedded = null;
        ushort[]? inheritedGlyphs = null;
        var differences = new Dictionary<ushort, string>();
        var encoding = ReadSimpleTextEncoding(font, type1: true, standardLatin: true,
            differenceNames: differences, readDefaultEncoding: ReadDefaultEncoding);
        var (first, widths) = ReadDeclaredSimpleTextWidths(font);
        NativePdfCffGeometry? geometry = null;
        if (withGeometry)
        {
            embedded ??= ReadTextCffFont(descriptor, cidKeyed: false);
            geometry = new(embedded, ReadCffGlyphs(embedded, encoding, differences, inheritedGlyphs), resourceOffset);
        }
        // The PDF encoding chooses the outline. ToUnicode can separately identify ligatures or other text.
        if (font.TryGetValue("ToUnicode", out var mapping))
            foreach (var (code, value) in NativePdfUnicodeMap.Read(ReadFontStream(mapping), _budget, codeBytes: 1))
                encoding[code] = value;
        return new(NativePdfUnicodeMap.SingleByte(encoding), Simple: new(first, widths, geometry, null, resourceOffset));

        Dictionary<ushort, string> ReadDefaultEncoding()
        {
            embedded ??= ReadTextCffFont(descriptor, cidKeyed: false);
            inheritedGlyphs = embedded.ReadCustomEncoding();
            if (inheritedGlyphs is null) return NativePdfSimpleFont.StandardLatin();
            var result = new Dictionary<ushort, string>();
            for (ushort code = 0; code < inheritedGlyphs.Length; code++)
                if (inheritedGlyphs[code] is > 0 and var glyph && CffLatinGlyphName(embedded.GlyphName(glyph)) is { } value)
                    result.Add(code, value);
            return result;
        }
    }

    private ushort[] ReadCffGlyphs(CffFont font, Dictionary<ushort, string> encoding,
        Dictionary<ushort, string> differences, ushort[]? inherited)
    {
        var names = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var standard = new Dictionary<string, ushort>(StringComparer.Ordinal);
        for (int index = 1; index < font.GlyphCount; index++)
        {
            _budget.Read();
            ushort glyph = (ushort)index;
            string name = font.GlyphName(glyph);
            if (!names.TryAdd(name, glyph)) throw Invalid();
            if (CffLatinGlyphName(name) is { } value && !standard.TryAdd(value, glyph))
                standard[value] = 0;
        }
        var selected = inherited ?? new ushort[256];
        if (inherited is null)
            foreach (var (code, value) in encoding)
                selected[code] = standard.GetValueOrDefault(value);
        foreach (var (code, name) in differences)
            selected[code] = names.GetValueOrDefault(name);
        return selected;
    }

    private static string? CffLatinGlyphName(string name) => NativePdfSimpleFont.LatinGlyphName(name) ?? name switch
    {
        "exclam" => "!", "numbersign" => "#", "dollar" => "$", "percent" => "%",
        "parenleft" => "(", "parenright" => ")", "asterisk" => "*", "plus" => "+", "comma" => ",",
        "period" => ".", "slash" => "/", "colon" => ":", "semicolon" => ";", "less" => "<",
        "equal" => "=", "greater" => ">", "question" => "?", "at" => "@", "bracketleft" => "[",
        "backslash" => "\\", "bracketright" => "]", "asciicircum" => "^", "underscore" => "_", "grave" => "`",
        "braceleft" => "{", "bar" => "|", "braceright" => "}", "asciitilde" => "~",
        "exclamdown" => "¡", "cent" => "¢", "sterling" => "£", "yen" => "¥", "brokenbar" => "¦",
        "section" => "§", "dieresis" => "¨", "copyright" => "©", "ordfeminine" => "ª", "logicalnot" => "¬",
        "registered" => "®", "macron" => "¯", "degree" => "°", "plusminus" => "±", "twosuperior" => "²",
        "threesuperior" => "³", "acute" => "´", "mu" => "µ", "paragraph" => "¶", "periodcentered" => "·",
        "cedilla" => "¸", "onesuperior" => "¹", "ordmasculine" => "º",
        "onequarter" => "¼", "onehalf" => "½", "threequarters" => "¾", "questiondown" => "¿",
        "Eth" => "Ð", "eth" => "ð", "Thorn" => "Þ", "thorn" => "þ", "multiply" => "×", "divide" => "÷",
        "quotesinglbase" => "‚", "quotedblbase" => "„", "florin" => "ƒ", "dagger" => "†", "daggerdbl" => "‡",
        "circumflex" => "ˆ", "perthousand" => "‰", "tilde" => "˜", "trademark" => "™",
        "breve" => "˘", "dotaccent" => "˙", "ring" => "˚", "hungarumlaut" => "˝", "ogonek" => "˛", "caron" => "ˇ",
        _ => null
    };

    private CffFont ReadTextCffFont(Dictionary<string, NativePdfValueRange> descriptor, bool cidKeyed)
    {
        if (descriptor.ContainsKey("FontFile") || descriptor.ContainsKey("FontFile2")) throw Invalid();
        var field = Required(descriptor, "FontFile3");
        var embedded = ReadObject(ReadReference(field));
        if (embedded.Stream is null) throw Invalid();
        string subtype = ReadName(Required(embedded.Fields, "Subtype"));
        if (subtype != "OpenType" && subtype != (cidKeyed ? "CIDFontType0C" : "Type1C")) throw Invalid();
        ReadOnlyMemory<byte> program = ReadFontStream(field, fontProgram: true);
        if (subtype == "OpenType")
        {
            if (!ManagedOpenTypeFace.TryOpen(program, 0, out var face) || face.IsVariable) throw Invalid();
            program = face.GetTable(0x43464620); // CFF
        }
        return new(program, cidKeyed, _budget);
    }
}
