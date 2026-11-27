namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private NativePdfTextFont ReadType3TextFont(Dictionary<string, NativePdfValueRange> font,
        NativePdfUnicodeMap unicode, bool withGeometry, int resourceOffset)
    {
        var matrix = ReadFormMatrix(Required(font, "FontMatrix"));
        // The text-showing operators advance horizontally. Ink keeps the full glyph-to-text transform.
        if (matrix.A <= 0 || matrix.B != 0) throw Invalid();
        var (first, widths) = ReadDeclaredSimpleTextWidths(font);
        for (int index = 0; index < widths.Length; index++)
        {
            widths[index] *= matrix.A * 1000;
            if (!double.IsFinite(widths[index]) || widths[index] > 10_000) throw Invalid();
        }

        var geometry = withGeometry ? ReadType3Geometry(font, matrix, resourceOffset) : null;
        return new(unicode, Simple: new(first, widths, geometry, null, resourceOffset));
    }

    private NativePdfType3Geometry ReadType3Geometry(Dictionary<string, NativePdfValueRange> font,
        NativePdfTextMatrix matrix, int resourceOffset)
    {
        var encoding = ReadDictionary(Required(font, "Encoding"));
        var differences = OpenPageValue(Required(encoding, "Differences"), out bool indirect);
        var procedures = ReadDictionary(Required(font, "CharProcs"));
        var glyphs = new NativePdfReference?[256];
        differences.OpenArray();
        int code = -1;
        while (!differences.TryCloseArray())
        {
            if (differences.Next == '/')
            {
                string name = differences.ReadName();
                if (code is < 0 or > byte.MaxValue || glyphs[code] is not null) throw Invalid();
                glyphs[code++] = ReadReference(Required(procedures, name));
            }
            else
            {
                code = differences.ReadUnsigned();
                if (code > byte.MaxValue || differences.Next != '/') throw Invalid();
            }
        }
        FinishPageValue(ref differences, indirect);
        NativePdfReference? undefined = procedures.TryGetValue(".notdef", out var fallback) ? ReadReference(fallback) : null;
        return new(matrix, glyphs, undefined, ReadType3GlyphBounds, resourceOffset);
    }

    private NativePdfBox ReadType3GlyphBounds(NativePdfReference reference)
    {
        byte[] bytes = ReadDecodedStream(reference);
        var cursor = new NativePdfStructureCursor(bytes, 0, bytes.Length, _budget);
        double width = cursor.ReadReal(), verticalWidth = cursor.ReadReal();
        var box = new NativePdfBox(cursor.ReadReal(), cursor.ReadReal(), cursor.ReadReal(), cursor.ReadReal());
        if (cursor.ReadOperator() != "d1" || width < 0 || verticalWidth != 0 ||
            box.Right < box.Left || box.Top < box.Bottom) throw Invalid();
        return box;
    }
}

internal sealed class NativePdfType3Geometry(NativePdfTextMatrix glyphToText, NativePdfReference?[] glyphs,
    NativePdfReference? undefined, Func<NativePdfReference, NativePdfBox> readBounds, int resourceOffset)
    : NativePdfEmbeddedFontGeometry(resourceOffset)
{
    private readonly Dictionary<NativePdfReference, NativePdfBox> _bounds = [];

    internal override NativePdfTextGlyph Place(ushort code, string text, double width, double points, double size,
        NativePdfTextMatrix matrix)
    {
        NativePdfBox? ink = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            var procedure = glyphs[code] ?? undefined ?? throw NativePdfStructure.Invalid();
            if (!_bounds.TryGetValue(procedure, out var box))
            {
                box = readBounds(procedure);
                _bounds.Add(procedure, box);
            }

            if (box.Right > box.Left && box.Top > box.Bottom)
            {
                var transform = glyphToText.Then(new(points, 0, 0, points, 0, 0)).Then(matrix);
                ink = NativePdfTextMatrix.Enclose(transform.Point(box.Left, box.Bottom), transform.Point(box.Right, box.Bottom),
                    transform.Point(box.Right, box.Top), transform.Point(box.Left, box.Top));
            }
        }
        return new(text, matrix.Point(0, 0), matrix.Point(width, 0), size, ink, ResourceOffset);
    }
}
