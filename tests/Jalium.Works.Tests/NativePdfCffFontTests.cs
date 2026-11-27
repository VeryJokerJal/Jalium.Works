using System.Buffers.Binary;
using System.Text;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class NativePdfCffFontTests
{
    [Theory]
    [InlineData("cid", "AB")]
    [InlineData("inherited-cid", "AB")]
    [InlineData("embedded", "AB")]
    [InlineData("differences", "XY")]
    public async Task UsesCffGlyphSelectionSeparateFromUnicodeAndMeasuresCubicInk(string encoding, string expected)
    {
        byte[] bytes = Pdf(encoding);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var copied, default));
        Assert.Equal(expected, copied);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 1, out var pages, default));
        var glyphs = Assert.Single(pages).Glyphs.ToArray();
        Assert.Equal(expected, string.Concat(glyphs.Select(glyph => glyph.Value)));
        Assert.Equal(2, glyphs.Length);
        Assert.Equal(new(16, 110), glyphs[0].Start);
        Assert.Equal(new(30, 110), glyphs[1].Start);
        AssertBounds(glyphs[0], 17, 110, 29, 122);
        AssertBounds(glyphs[1], 30, 110, 38, 122);
        var match = Assert.Single(await DocumentOutput.FindPdfAsync([.. bytes], expected));
        Assert.NotEmpty(Assert.Single(match.Occurrences).Bounds);
        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 5, null, null, default, out var recovered));
        Assert.Equal(expected, Assert.Single(recovered.Document!.Paragraphs).Text);
    }

    [Fact]
    public void InvalidCharStringKeepsDeclaredTextAvailable()
    {
        byte[] bytes = Pdf("differences", invalidOutline: true);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var copied, default));
        Assert.Equal("XY", copied);
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 1, out _, default));
        Assert.False(DocumentOutput.TryRecoverNativePdf(bytes, 5, null, null, default, out _));
    }

    private static void AssertBounds(NativePdfTextGlyph glyph, double left, double bottom, double right, double top)
    {
        var box = Assert.IsType<NativePdfBox>(glyph.Ink);
        Assert.Equal(left, box.Left, 8);
        Assert.Equal(bottom, box.Bottom, 8);
        Assert.Equal(right, box.Right, 8);
        Assert.Equal(top, box.Top, 8);
    }

    private static byte[] Pdf(string encoding, bool invalidOutline = false)
    {
        bool inherited = encoding == "inherited-cid";
        bool cid = encoding == "cid" || inherited;
        bool differences = encoding == "differences";
        using var output = new MemoryStream();
        var writer = new NativePdfObjects(output, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve(), content = writer.Reserve(),
            font = writer.Reserve(), descriptor = writer.Reserve(), embedded = writer.Reserve();
        int descendant = cid ? writer.Reserve() : 0;
        int map = cid || differences ? writer.Reserve() : 0;
        int sourceMap = inherited ? writer.Reserve() : 0;
        int sourceBase = inherited ? writer.Reserve() : 0;
        int unicodeBase = inherited ? writer.Reserve() : 0;
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 200 160] /Contents {content} 0 R " +
            $"/Resources << /Font << /F1 {font} 0 R >> >> >>");
        string codes = inherited ? "41A002" : cid ? "002A01F4" : "4241";
        writer.Stream(content, "", Encoding.ASCII.GetBytes($"BT /F1 20 Tf 16 110 Td <{codes}> Tj ET"));
        if (cid)
        {
            string cmap = inherited ? $"{sourceMap} 0 R" : "/Identity-H";
            writer.Object(font, $"<< /Type /Font /Subtype /Type0 /BaseFont /TestCff /Encoding {cmap} " +
                $"/DescendantFonts [{descendant} 0 R] /ToUnicode {map} 0 R >>");
            writer.Object(descendant, $"<< /Type /Font /Subtype /CIDFontType0 /BaseFont /TestCff /FontDescriptor {descriptor} 0 R " +
                "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /W [42 [700] 500 [500]] >>");
        }
        else
        {
            string supplement = differences
                ? $"/Encoding << /Type /Encoding /BaseEncoding /WinAnsiEncoding /Differences [65 /B /A] >> /ToUnicode {map} 0 R " : "";
            writer.Object(font, $"<< /Type /Font /Subtype /Type1 /BaseFont /TestCff /FontDescriptor {descriptor} 0 R " +
                $"/FirstChar 65 /LastChar 66 /Widths [500 700] {supplement}>>");
        }
        if (inherited)
        {
            const string bounds = "2 begincodespacerange\n<20> <7F>\n<A000> <A0FF>\nendcodespacerange\n";
            WriteMap(sourceBase, "BaseEncoding", 1, bounds + "2 begincidchar\n<41> 500\n<A002> 500\nendcidchar");
            WriteMap(sourceMap, "MappedEncoding", 1, "1 begincidchar\n<41> 42\nendcidchar", sourceBase, "BaseEncoding");
            WriteMap(unicodeBase, "BaseUnicode", 2, bounds + "2 beginbfchar\n<41> <0042>\n<A002> <0042>\nendbfchar");
            WriteMap(map, "MappedUnicode", 2, "1 beginbfchar\n<41> <0041>\nendbfchar", unicodeBase, "BaseUnicode");
        }
        else if (map != 0)
        {
            string bounds = cid ? "<0000> <ffff>" : "<00> <ff>";
            string values = cid ? "<002A> <0041> <01F4> <0042>" : "<42> <0058> <41> <0059>";
            writer.Stream(map, "", Encoding.ASCII.GetBytes($"""
                /CIDInit /ProcSet findresource begin
                12 dict begin
                begincmap
                /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def
                /CMapName /TestCffUnicode def
                /CMapType 2 def
                1 begincodespacerange
                {bounds}
                endcodespacerange
                2 beginbfchar
                {values}
                endbfchar
                endcmap
                CMapName currentdict /CMap defineresource pop
                end
                end
                """));
        }
        writer.Object(descriptor, $"<< /Type /FontDescriptor /FontName /TestCff /Flags 32 /FontBBox [0 0 700 800] " +
            $"/Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /ItalicAngle 0 /FontFile3 {embedded} 0 R >>");
        writer.Stream(embedded, $"/Subtype /{(cid ? "CIDFontType0C" : "Type1C")}", Font(cid, invalidOutline));
        writer.Finish(catalog, 0);
        return output.ToArray();

        void WriteMap(int objectId, string name, int type, string sections, int baseObject = 0, string? baseName = null)
        {
            string fields = type == 1 ? $"/Type /CMap /CMapName /{name} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " : "";
            if (baseObject != 0) fields += $"/UseCMap {baseObject} 0 R";
            writer.Stream(objectId, fields, Encoding.ASCII.GetBytes(NativePdfExternalTextTests.CMap(name, type, sections, baseName)));
        }
    }

    private static byte[] Font(bool cid, bool invalidOutline)
    {
        byte[] header = [1, 0, 4, 4], name = Index("TestCff"u8.ToArray());
        byte[] strings = cid ? Index("Adobe"u8.ToArray(), "Identity"u8.ToArray()) : Index();
        byte[] global = Index([.. Number(0), .. Number(800), .. Number(600), .. Number(0),
            .. Number(0), .. Number(-800), 8, 11]);
        byte[] notdef = [14];
        byte[] first = [.. Number(50), .. Number(0), 21, .. Number(invalidOutline ? 1000 : -107), 29, 14];
        byte[] second = [.. Number(0), .. Number(0), 21, .. Number(-107), 10, 14];
        byte[] charStrings = Index(notdef, first, second);
        byte[] charset = cid ? [0, 0, 42, 1, 244] : [0, 0, 34, 0, 35];
        byte[] selection = cid ? [3, 0, 2, 0, 0, 0, 0, 2, 1, 0, 3] : [0, 2, 66, 65];
        byte[] privateDict = [.. DictInteger(6), 19];
        byte[] local = Index([.. Number(400), .. Number(0), .. Number(0), .. Number(600),
            .. Number(-400), .. Number(0), 5, 11]);
        int charsetStart = header.Length + name.Length + Top(0, 0, 0, 0).Length + strings.Length + global.Length;
        int charStringsStart = charsetStart + charset.Length;
        int selectionStart = charStringsStart + charStrings.Length;
        int dictionariesStart = selectionStart + selection.Length;
        int privateStart = dictionariesStart + (cid ? Dictionaries(0).Length : 0);
        var top = Top(charsetStart, charStringsStart, selectionStart, cid ? dictionariesStart : privateStart);
        byte[] dictionaries = cid ? Dictionaries(privateStart) : [];
        return [.. header, .. name, .. top, .. strings, .. global, .. charset, .. charStrings,
            .. selection, .. dictionaries, .. privateDict, .. local];

        byte[] Top(int charsetAt, int charsAt, int codesAt, int endAt) => cid
            ? Index([.. DictInteger(391), .. DictInteger(392), .. DictInteger(0), 12, 30,
                .. DictInteger(charsetAt), 15, .. DictInteger(charsAt), 17,
                .. DictInteger(endAt), 12, 36, .. DictInteger(codesAt), 12, 37])
            : Index([.. DictInteger(charsetAt), 15, .. DictInteger(codesAt), 16, .. DictInteger(charsAt), 17,
                .. DictInteger(privateDict.Length), .. DictInteger(endAt), 18]);

        byte[] Dictionaries(int privateAt) => Index(
            [.. DictInteger(0), .. DictInteger(privateAt), 18],
            [.. DictInteger(privateDict.Length), .. DictInteger(privateAt), 18]);
    }

    private static byte[] Number(int value)
    {
        byte[] result = [28, 0, 0];
        BinaryPrimitives.WriteInt16BigEndian(result.AsSpan(1), checked((short)value));
        return result;
    }

    private static byte[] DictInteger(int value)
    {
        byte[] result = [29, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(1), value);
        return result;
    }

    private static byte[] Index(params byte[][] objects)
    {
        if (objects.Length == 0) return [0, 0];
        var bytes = new List<byte> { 0, (byte)objects.Length, 1, 1 };
        int offset = 1;
        foreach (byte[] item in objects) bytes.Add(checked((byte)(offset += item.Length)));
        foreach (byte[] item in objects) bytes.AddRange(item);
        return bytes.ToArray();
    }
}
