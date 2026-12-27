using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private const int MaximumDecodedTextBytes = 8 * 1024 * 1024;
    private const int MaximumEmbeddedFontBytes = 64 * 1024 * 1024;
    private const int MaximumDecodedFontBytes = 128 * 1024 * 1024;
    private readonly Dictionary<NativePdfValueRange, NativePdfTextFont> _searchFonts = [];
    private readonly Dictionary<NativePdfReference, byte[]> _fontStreams = [];
    private int _decodedTextBytes;
    private int _decodedFontBytes;

    internal static bool TryReadPageText(ReadOnlyMemory<byte> bytes, int pageNumber, [NotNullWhen(true)] out string? text,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        text = null;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            var document = new NativePdfStructure(bytes, token);
            text = document.ReadDocumentPageText(document.Read(), pageNumber);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
    }

    internal static bool TryReadSearchPages(ReadOnlyMemory<byte> bytes, int maximumPages,
        out ImmutableArray<NativePdfTextSearchPage> pages, CancellationToken token)
        => TryReadPositionedPages(bytes, maximumPages, out pages, token, NativePdfTextClipMode.Search);

    internal static bool TryReadLayoutPages(ReadOnlyMemory<byte> bytes, int maximumPages,
        out ImmutableArray<NativePdfTextSearchPage> pages, CancellationToken token)
        => TryReadPositionedPages(bytes, maximumPages, out pages, token, NativePdfTextClipMode.Layout);

    internal static bool TryReadUnclippedTextPages(ReadOnlyMemory<byte> bytes, int maximumPages,
        out ImmutableArray<NativePdfTextSearchPage> pages, CancellationToken token)
        => TryReadPositionedPages(bytes, maximumPages, out pages, token, NativePdfTextClipMode.Ignore);

    private static bool TryReadPositionedPages(ReadOnlyMemory<byte> bytes, int maximumPages,
        out ImmutableArray<NativePdfTextSearchPage> pages, CancellationToken token, NativePdfTextClipMode clipMode)
    {
        token.ThrowIfCancellationRequested();
        pages = default;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            var document = new NativePdfStructure(bytes, token);
            return document.ReadDocumentPositionedPages(document.Read(), maximumPages, out pages, clipMode);
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
    }

    private string ReadDocumentPageText(NativePdfMetadata metadata, int pageNumber)
    {
        if (pageNumber < 1 || pageNumber > metadata.Pages.Length)
            throw new ArgumentOutOfRangeException(nameof(pageNumber));
        return ReadProgram(_pageReferences[pageNumber - 1], null, allowAdvancingFonts: true,
            pageRotation: metadata.Pages[pageNumber - 1].Rotation)?.Read() ?? "";
    }

    private bool ReadDocumentPositionedPages(NativePdfMetadata metadata, int maximumPages,
        out ImmutableArray<NativePdfTextSearchPage> pages, NativePdfTextClipMode clipMode)
    {
        pages = default;
        if (metadata.Pages.Length > maximumPages) return false;
        var result = ImmutableArray.CreateBuilder<NativePdfTextSearchPage>(metadata.Pages.Length);
        int glyphs = 0;
        for (int i = 0; i < metadata.Pages.Length; i++)
        {
            var frame = metadata.Pages[i];
            var page = ReadPositionedGlyphs(frame, i, clipMode);
            glyphs += page.Count;
            if (glyphs > 250_000) return false;
            result.Add(new(frame, page));
        }
        pages = result.MoveToImmutable();
        return true;
    }

    private IReadOnlyList<NativePdfTextGlyph> ReadPositionedGlyphs(NativePdfPageMetadata frame, int index,
        NativePdfTextClipMode clipMode)
    {
        var program = ReadProgram(_pageReferences[index], new NativePdfTextClip(frame.CropBox, clipMode),
            allowAdvancingFonts: clipMode != NativePdfTextClipMode.Layout, pageRotation: frame.Rotation);
        return program?.ReadGlyphs() ?? [];
    }

    private NativePdfTextProgram? ReadProgram(NativePdfReference page, NativePdfTextClip? clip,
        Dictionary<int, string>? recoveryFonts = null, bool allowAdvancingFonts = false, int pageRotation = 0,
        bool inspectOcrText = false, bool recordReplayLayout = false)
    {
        var fields = GetPageObject(page);
        if (!fields.TryGetValue("Contents", out var contents)) return null;
        if (inspectOcrText || clip?.Mode == NativePdfTextClipMode.Selection)
        {
            var value = OpenPageValue(contents, out bool indirect);
            if (value.TryKeyword("null"u8))
            {
                FinishPageValue(ref value, indirect);
                return null;
            }
        }
        var forms = new Dictionary<NativePdfReference, NativePdfTextForm?>();
        var resources = CreateTextResources(ReadTextResources(fields), forms, clip is not null || recordReplayLayout, recoveryFonts,
            allowAdvancingFonts, inspectOcrText);
        return new NativePdfTextProgram(ReadTextContents(contents), _budget, _token, resources, clip,
            recoveryFonts is not null, pageRotation, inspectOcrText, recordReplayLayout);
    }

    private NativePdfTextResources CreateTextResources(Dictionary<string, NativePdfValueRange> resources,
        Dictionary<NativePdfReference, NativePdfTextForm?> forms, bool withGeometry,
        Dictionary<int, string>? recoveryFonts, bool allowAdvancingFonts, bool inspectOcrText)
    {
        var fonts = ReadResourceGroup(resources, "Font");
        var xObjects = ReadResourceGroup(resources, "XObject");
        var paint = ReadResourceGroup(resources, "ExtGState");
        var fontsByName = new Dictionary<string, NativePdfTextFont>(StringComparer.Ordinal);
        var objectsByName = new Dictionary<string, NativePdfTextForm?>(StringComparer.Ordinal);
        var verifiedPaint = new Dictionary<string, bool?>(StringComparer.Ordinal);
        Dictionary<string, NativePdfValueRange>? shading = null;
        var verifiedShading = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, NativePdfValueRange>? properties = null;
        var propertiesByName = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        Dictionary<string, NativePdfValueRange>? colorSpaces = null;
        var verifiedInks = new HashSet<string>(StringComparer.Ordinal);
        return new(Font, ResolveObject, VerifyPaint, VerifyShading, MarkedProperties, VerifySeparation);

        void VerifySeparation(string name)
        {
            if (verifiedInks.Contains(name)) return;
            colorSpaces ??= ReadResourceGroup(resources, "ColorSpace");
            var cursor = OpenPageValue(Required(colorSpaces, name), out bool indirect);
            cursor.OpenArray();
            if (cursor.ReadName() != "Separation" || cursor.ReadName() is "None" or "All" ||
                cursor.ReadName() != "DeviceRGB") throw Invalid();
            var tint = ReadDictionary(TakeExcerptValue(ref cursor));
            if (ReadInteger(Required(tint, "FunctionType")) != 2 || !cursor.TryCloseArray()) throw Invalid();
            FinishPageValue(ref cursor, indirect);
            verifiedInks.Add(name);
        }

        NativePdfTextFont Font(string name)
        {
            if (fontsByName.TryGetValue(name, out var existing)) return existing;
            var fontValue = Required(fonts, name);
            if (withGeometry && _searchFonts.TryGetValue(fontValue, out existing))
            {
                if (!allowAdvancingFonts && recoveryFonts is null && existing.UsesTextAdvances) throw Invalid();
                fontsByName.Add(name, existing);
                return existing;
            }
            var font = ReadDictionary(fontValue);
            if (ReadName(Required(font, "Type")) != "Font")
                throw Invalid();
            string subtype = ReadName(Required(font, "Subtype"));
            if (allowAdvancingFonts && subtype == "Type3")
            {
                var unicode = ReadCompositeToUnicode(Required(font, "ToUnicode"), fixedLength: 1);
                var type3Font = unicode.Name == "WorksOCRUnicode"
                    ? ReadOcrLayerFont(font, unicode)
                    : ReadType3TextFont(font, unicode, withGeometry, fontValue.Start);
                if (recoveryFonts is not null)
                    recoveryFonts.Add(fontValue.Start, font.TryGetValue("Name", out var type3Name) ? ReadName(type3Name) : "");
                fontsByName.Add(name, type3Font);
                if (withGeometry) _searchFonts.Add(fontValue, type3Font);
                return type3Font;
            }
            if (subtype == "Type1" && (allowAdvancingFonts || recoveryFonts is not null) ||
                subtype == "TrueType" && allowAdvancingFonts)
            {
                var simple = ReadSimpleTextFont(font, withGeometry, fontValue.Start, type1: subtype == "Type1");
                recoveryFonts?.Add(fontValue.Start, ReadName(Required(font, "BaseFont")));
                fontsByName.Add(name, simple);
                if (withGeometry) _searchFonts.Add(fontValue, simple);
                return simple;
            }
            if (subtype != "Type0") throw Invalid();
            var encoding = ReadCidEncoding(Required(font, "Encoding"));
            var descendants = Required(font, "DescendantFonts");
            var cursor = Cursor(descendants.Start, descendants.End);
            cursor.OpenArray();
            var descendant = ReadObject(cursor.ReadReference());
            if (!cursor.TryCloseArray() || !cursor.AtEnd || descendant.Stream is not null ||
                ReadName(Required(descendant.Fields, "Type")) != "Font")
                throw Invalid();
            string cidSubtype = ReadName(Required(descendant.Fields, "Subtype"));
            if (cidSubtype is not ("CIDFontType0" or "CIDFontType2")) throw Invalid();
            bool cff = cidSubtype == "CIDFontType0";
            bool identity = encoding.IsIdentity;
            var map = ReadCompositeToUnicode(Required(font, "ToUnicode"), identity ? 2 : 0);
            if (!identity || encoding.IsVertical || map.Name != "JaliumWorksUnicode")
            {
                if (!allowAdvancingFonts && (recoveryFonts is null || !cff)) throw Invalid();
                if (recoveryFonts is not null)
                    recoveryFonts.Add(fontValue.Start, ReadName(Required(descendant.Fields, "BaseFont")));
                var cidFont = new NativePdfTextFont(map, Cid: ReadCidFont(descendant.Fields, encoding, withGeometry, fontValue.Start, cff));
                fontsByName.Add(name, cidFont);
                if (withGeometry) _searchFonts.Add(fontValue, cidFont);
                return cidFont;
            }
            string? recoveryFontName = null;
            if (recoveryFonts is not null)
            {
                recoveryFontName = ReadName(Required(descendant.Fields, "BaseFont"));
                if (recoveryFontName != ReadName(Required(font, "BaseFont"))) throw Invalid();
                recoveryFonts.Add(fontValue.Start, recoveryFontName);
            }
            var resolved = new NativePdfTextFont(map, withGeometry ?
                ReadFontGeometry(descendant.Fields, map.FixedWidth(2), fontValue.Start, recoveryFontName, cff) : null);
            fontsByName.Add(name, resolved);
            if (withGeometry) _searchFonts.Add(fontValue, resolved);
            return resolved;
        }

        NativePdfTextForm? ResolveObject(string name)
        {
            if (objectsByName.TryGetValue(name, out var form)) return form;
            var reference = ReadReference(Required(xObjects, name));
            if (!forms.TryGetValue(reference, out form))
            {
                form = ReadForm(reference);
                forms.Add(reference, form);
            }
            objectsByName.Add(name, form);
            return form;
        }

        NativePdfTextForm? ReadForm(NativePdfReference reference)
        {
            var xObject = ReadObject(reference);
            var fields = xObject.Fields;
            if (xObject.Stream is null || fields.TryGetValue("Type", out var type) && ReadName(type) != "XObject")
                throw Invalid();
            string subtype = ReadName(Required(fields, "Subtype"));
            if (subtype == "Image" && fields.ContainsKey("Type")) return null;
            if (subtype != "Form" || recoveryFonts is not null && !allowAdvancingFonts || fields.ContainsKey("Ref") ||
                fields.ContainsKey("OPI") || fields.ContainsKey("OC") ||
                fields.TryGetValue("FormType", out var formType) && ReadInteger(formType) != 1)
                throw Invalid();
            if (fields.TryGetValue("Group", out var group)) VerifyIsolatedGroup(group);
            var bounds = ReadBox(Required(fields, "BBox"));
            var matrix = fields.TryGetValue("Matrix", out var value) ? ReadFormMatrix(value) : NativePdfTextMatrix.Identity;
            var localResources = fields.TryGetValue("Resources", out var local) ?
                CreateTextResources(ReadDictionary(local), forms, withGeometry, recoveryFonts, allowAdvancingFonts, inspectOcrText) : null;
            return new(reference, ReadDecodedStream(reference), bounds, matrix, localResources);
        }

        bool? VerifyPaint(string name)
        {
            if (verifiedPaint.TryGetValue(name, out var previous)) return previous;
            var state = ReadDictionary(Required(paint, name));
            if (state.TryGetValue("Type", out var type) && ReadName(type) != "ExtGState")
                throw Invalid();
            bool? fillVisible = null;
            foreach (var (key, range) in state)
            {
                if (key == "Type") continue;
                var cursor = Cursor(range.Start, range.End);
                if (key == "ca")
                {
                    double alpha = cursor.ReadReal();
                    if (alpha is not (>= 0 and <= 1) || !cursor.AtEnd) throw Invalid();
                    fillVisible = alpha > 0;
                    continue;
                }
                bool supported = key switch
                {
                    "BM" => cursor.ReadName() == "Normal",
                    "CA" => cursor.ReadReal() is >= 0 and <= 1,
                    "LC" or "LJ" => cursor.ReadInteger() is >= 0 and <= 2,
                    "LW" => cursor.ReadReal() >= 0,
                    "ML" => cursor.ReadReal() >= 1,
                    "SA" => cursor.TryKeyword("true"u8) || cursor.TryKeyword("false"u8),
                    _ => false
                };
                if (!supported || !cursor.AtEnd) throw Invalid();
            }
            verifiedPaint.Add(name, fillVisible);
            return fillVisible;
        }

        void VerifyShading(string name)
        {
            if (verifiedShading.Contains(name)) return;
            shading ??= ReadResourceGroup(resources, "Shading");
            var fields = ReadDictionary(Required(shading, name));
            if (ReadInteger(Required(fields, "ShadingType")) is < 1 or > 7 || !fields.ContainsKey("ColorSpace"))
                throw Invalid();
            verifiedShading.Add(name);
        }

        ReadOnlyMemory<byte> MarkedProperties(string name)
        {
            // Strings in named resource objects use their own encryption context.
            if (_protectedSecurity is not null) throw Invalid();
            if (propertiesByName.TryGetValue(name, out var dictionary)) return dictionary;
            properties ??= ReadResourceGroup(resources, "Properties");
            var cursor = OpenPageValue(Required(properties, name), out bool indirect);
            if (!cursor.AtDictionary) throw Invalid();
            int start = cursor.Position;
            cursor.SkipValue();
            dictionary = _input[start..cursor.Position];
            FinishPageValue(ref cursor, indirect);
            propertiesByName.Add(name, dictionary);
            return dictionary;
        }
    }

    private void VerifyIsolatedGroup(NativePdfValueRange value)
    {
        var fields = ReadDictionary(value);
        if (ReadName(Required(fields, "S")) != "Transparency" || !IsKeyword(Required(fields, "I"), "true"u8))
            throw Invalid();
        foreach (var (key, range) in fields)
        {
            bool supported = key switch
            {
                "S" or "I" => true,
                "Type" => ReadName(range) == "Group",
                "K" => IsKeyword(range, "false"u8),
                "CS" => ReadName(range) is "DeviceGray" or "DeviceRGB" or "DeviceCMYK",
                _ => false
            };
            if (!supported) throw Invalid();
        }

        bool IsKeyword(NativePdfValueRange range, ReadOnlySpan<byte> name)
        {
            var cursor = Cursor(range.Start, range.End);
            return cursor.TryKeyword(name) && cursor.AtEnd;
        }
    }

    private NativePdfTextMatrix ReadFormMatrix(NativePdfValueRange range)
    {
        var cursor = OpenPageValue(range, out bool indirect);
        cursor.OpenArray();
        var matrix = new NativePdfTextMatrix(cursor.ReadReal(), cursor.ReadReal(), cursor.ReadReal(), cursor.ReadReal(),
            cursor.ReadReal(), cursor.ReadReal());
        double determinant = matrix.A * matrix.D - matrix.B * matrix.C;
        if (!double.IsFinite(determinant) || determinant == 0 || !cursor.TryCloseArray()) throw Invalid();
        FinishPageValue(ref cursor, indirect);
        return matrix;
    }

    private NativePdfTextFont ReadSimpleTextFont(Dictionary<string, NativePdfValueRange> font, bool withGeometry, int resourceOffset,
        bool type1)
    {
        if (type1 && font.TryGetValue("FontDescriptor", out var fontDescriptor))
        {
            var fields = ReadDictionary(fontDescriptor);
            if (fields.ContainsKey("FontFile3"))
                return ReadCffSimpleTextFont(font, fields, withGeometry, resourceOffset);
        }
        if (!type1 && !font.ContainsKey("Encoding") && font.TryGetValue("ToUnicode", out var symbolicMapping))
            return ReadSymbolicTrueTypeFont(font, symbolicMapping, withGeometry, resourceOffset);

        if (type1 && !font.ContainsKey("Encoding") && !font.ContainsKey("Widths") && !font.ContainsKey("FontDescriptor"))
        {
            string name = ReadName(Required(font, "BaseFont"));
            if (name is "Symbol" or "ZapfDingbats")
            {
                var (symbols, advances, bounds) = NativePdfStandardSymbolFonts.Read(name, withGeometry);
                if (font.TryGetValue("ToUnicode", out var symbolMap))
                    foreach (var entry in NativePdfUnicodeMap.Read(ReadFontStream(symbolMap), _budget, codeBytes: 1))
                        symbols[entry.Key] = entry.Value;
                return new(NativePdfUnicodeMap.SingleByte(symbols), Simple: new(0, advances, null, bounds, resourceOffset));
            }
        }

        string? standardFont = type1 ? ReadBareLatinType1Name(font) : null;
        var unicode = ReadSimpleTextEncoding(font, type1, standardFont is not null);
        var (first, widths) = standardFont is { } faceName
            ? (0, NativePdfStandardFontWidths.Read(faceName, unicode))
            : ReadDeclaredSimpleTextWidths(font);
        NativePdfBox?[]? standardBounds = null;
        if (type1 && withGeometry)
        {
            if (standardFont is null) throw Invalid();
            standardBounds = NativePdfStandardFontBounds.Read(standardFont, unicode);
        }
        if (font.TryGetValue("ToUnicode", out var mapping))
        {
            foreach (var entry in NativePdfUnicodeMap.Read(ReadFontStream(mapping), _budget, codeBytes: 1))
            {
                if (withGeometry && (!unicode.TryGetValue(entry.Key, out string? expected) || entry.Value != expected))
                    throw Invalid();
                unicode[entry.Key] = entry.Value;
            }
        }
        NativePdfSimpleFontGeometry? geometry = null;
        if (withGeometry && !type1)
        {
            var descriptor = ReadDictionary(Required(font, "FontDescriptor"));
            int flags = ReadInteger(Required(descriptor, "Flags"));
            if (flags < 0 || (flags & 36) != 32) throw Invalid();
            var face = ReadTextTrueTypeFace(descriptor);
            geometry = new(face, face.ReadWindowsBmpGlyphs(unicode), resourceOffset);
        }
        return new(NativePdfUnicodeMap.SingleByte(unicode), Simple: new(first, widths, geometry, standardBounds, resourceOffset));
    }

    private NativePdfTextFont ReadSymbolicTrueTypeFont(Dictionary<string, NativePdfValueRange> font, NativePdfValueRange mapping,
        bool withGeometry, int resourceOffset)
    {
        var descriptor = ReadDictionary(Required(font, "FontDescriptor"));
        int flags = ReadInteger(Required(descriptor, "Flags"));
        if (flags < 0 || (flags & 36) != 4 || !descriptor.ContainsKey("FontFile2")) throw Invalid();
        var unicode = NativePdfUnicodeMap.Read(ReadFontStream(mapping), _budget, codeBytes: 1);
        var (first, widths) = ReadDeclaredSimpleTextWidths(font);
        NativePdfSimpleFontGeometry? geometry = null;
        if (withGeometry)
        {
            var face = ReadTextTrueTypeFace(descriptor, byGlyphId: true, allowAppleTrueType: true);
            geometry = new(face, face.ReadPdfMacRomanSymbolGlyphs(), resourceOffset);
        }
        return new(NativePdfUnicodeMap.SingleByte(unicode), Simple: new(first, widths, geometry, null, resourceOffset));
    }

    private Dictionary<ushort, string> ReadSimpleTextEncoding(Dictionary<string, NativePdfValueRange> font, bool type1,
        bool standardLatin, Dictionary<ushort, string>? differenceNames = null,
        Func<Dictionary<ushort, string>>? readDefaultEncoding = null)
    {
        if (!font.TryGetValue("Encoding", out var encoding))
            return ReadStandardLatin();

        var cursor = OpenPageValue(encoding, out bool indirect);
        if (type1 && cursor.AtDictionary)
        {
            var fields = cursor.ReadDictionary();
            FinishPageValue(ref cursor, indirect);
            if (fields.Keys.Any(key => key is not ("Type" or "BaseEncoding" or "Differences")) ||
                fields.TryGetValue("Type", out var type) && ReadName(type) != "Encoding")
                throw Invalid();
            var unicode = fields.TryGetValue("BaseEncoding", out var baseEncoding)
                ? ReadNamedEncoding(ReadName(baseEncoding)) : ReadStandardLatin();
            if (fields.TryGetValue("Differences", out var differences))
            {
                if (!standardLatin) throw Invalid();
                ApplySimpleEncodingDifferences(differences, unicode, differenceNames);
            }
            return unicode;
        }
        string name = cursor.ReadName();
        FinishPageValue(ref cursor, indirect);
        return ReadNamedEncoding(name);

        Dictionary<ushort, string> ReadNamedEncoding(string name) => name switch
        {
            "WinAnsiEncoding" => NativePdfSimpleFont.WinAnsi(),
            "MacRomanEncoding" when standardLatin => NativePdfSimpleFont.MacRoman(),
            _ => throw Invalid()
        };

        Dictionary<ushort, string> ReadStandardLatin()
        {
            if (readDefaultEncoding is { } useEmbeddedEncoding) return useEmbeddedEncoding();
            return standardLatin ? NativePdfSimpleFont.StandardLatin() : throw Invalid();
        }
    }

    private void ApplySimpleEncodingDifferences(NativePdfValueRange differences, Dictionary<ushort, string> unicode,
        Dictionary<ushort, string>? differenceNames)
    {
        var cursor = OpenPageValue(differences, out bool indirect);
        Span<bool> replaced = stackalloc bool[256];
        replaced.Clear();
        cursor.OpenArray();
        while (!cursor.TryCloseArray())
        {
            int code = cursor.ReadUnsigned();
            do
            {
                if (code > byte.MaxValue || replaced[code]) throw Invalid();
                string name = cursor.ReadName();
                if (differenceNames is null)
                {
                    if (NativePdfSimpleFont.LatinGlyphName(name) is not { } value || code == 32 && value != " ")
                        throw Invalid();
                    unicode[(ushort)code] = value;
                }
                else
                {
                    differenceNames.Add((ushort)code, name);
                    if (CffLatinGlyphName(name) is { } value) unicode[(ushort)code] = value;
                    else unicode.Remove((ushort)code);
                }
                replaced[code++] = true;
            }
            while (cursor.Next == '/');
        }
        FinishPageValue(ref cursor, indirect);
    }

    private (int First, double[] Widths) ReadDeclaredSimpleTextWidths(Dictionary<string, NativePdfValueRange> font)
    {
        int first = ReadInteger(Required(font, "FirstChar")), last = ReadInteger(Required(font, "LastChar"));
        if (first < 0 || last < first || last > byte.MaxValue) throw Invalid();
        var widths = new double[last - first + 1];
        var array = OpenPageValue(Required(font, "Widths"), out bool indirect);
        array.OpenArray();
        for (int index = 0; index < widths.Length; index++)
        {
            widths[index] = array.ReadReal();
            if (widths[index] is < 0 or > 10_000) throw Invalid();
        }
        if (!array.TryCloseArray()) throw Invalid();
        FinishPageValue(ref array, indirect);
        return (first, widths);
    }

    private string? ReadBareLatinType1Name(Dictionary<string, NativePdfValueRange> font)
    {
        if (font.ContainsKey("Widths") || font.ContainsKey("FirstChar") || font.ContainsKey("LastChar") ||
            font.ContainsKey("FontDescriptor")) return null;
        string name = ReadName(Required(font, "BaseFont"));
        return NativePdfStandardFontWidths.Supports(name) ? name : null;
    }

    private Dictionary<string, NativePdfValueRange> ReadTextResources(Dictionary<string, NativePdfValueRange> fields)
    {
        for (int depth = 0; depth <= MaximumPageDepth; depth++)
        {
            if (fields.TryGetValue("Resources", out var resources)) return ReadDictionary(resources);
            if (!fields.TryGetValue("Parent", out var parent)) return new(StringComparer.Ordinal);
            fields = GetPageObject(ReadReference(parent));
        }
        throw Invalid();
    }

    private byte[] ReadTextContents(NativePdfValueRange contents)
    {
        var cursor = Cursor(contents.Start, contents.End);
        bool indirect = cursor.Next != '[';
        if (indirect)
        {
            var reference = ReadReference(contents);
            cursor = OpenEntry(GetEntry(reference));
            if (cursor.Next != '[') return ReadDecodedStream(reference);
        }

        cursor.OpenArray();
        using var output = new MemoryStream();
        try
        {
            int count = 0;
            while (!cursor.TryCloseArray())
            {
                if (++count > 64) throw Invalid();
                WriteProtectedScratch(output, ReadDecodedStream(cursor.ReadReference()));
                WriteProtectedScratch(output, "\n"u8);
            }
            if (indirect && !cursor.TryKeyword("endobj"u8) || !cursor.AtEnd) throw Invalid();
            return RetainSensitiveText(output.ToArray());
        }
        finally { ClearSensitiveText(output); }
    }

    private NativePdfTextFontGeometry ReadFontGeometry(Dictionary<string, NativePdfValueRange> descendant,
        Dictionary<ushort, string> unicode, int fontResourceOffset, string? recoveryFontName, bool cff)
    {
        var descriptor = ReadDictionary(Required(descendant, "FontDescriptor"));
        var compact = cff ? ReadTextCffFont(descriptor, cidKeyed: true) : null;
        var trueType = cff ? null : ReadTextTrueTypeFace(descriptor);
        byte[]? cidToGid = null;
        if (compact is not null)
        {
            string fontName = ReadName(Required(descriptor, "FontName"));
            if (descendant.ContainsKey("CIDToGIDMap") || compact.GlyphCount != unicode.Count + 1 ||
                compact.Name != fontName || fontName != ReadName(Required(descendant, "BaseFont"))) throw Invalid();
        }
        else
        {
            if (recoveryFontName is not null && (recoveryFontName != trueType!.PostScriptName ||
                recoveryFontName != ReadName(Required(descriptor, "FontName")))) throw Invalid();
            cidToGid = ReadFontStream(Required(descendant, "CIDToGIDMap"));
            if (cidToGid.Length != 2 * (unicode.Count + 1)) throw Invalid();
        }
        var value = Required(descendant, "W");
        var cursor = Cursor(value.Start, value.End);
        cursor.OpenArray();
        if (cursor.ReadUnsigned() != 1) throw Invalid();
        cursor.OpenArray();
        var widths = new double[unicode.Count];
        for (int i = 0; i < widths.Length; i++)
        {
            ushort cid = (ushort)(i + 1);
            if (!unicode.ContainsKey(cid)) throw Invalid();
            widths[i] = cursor.ReadReal();
            if (compact is not null)
            {
                if (compact.GlyphForCid(cid) != cid || widths[i] is < 0 or > 10_000) throw Invalid();
                continue;
            }
            ushort glyph = BinaryPrimitives.ReadUInt16BigEndian(cidToGid.AsSpan(2 * cid, 2));
            double nominalWidth = trueType!.GetAdvance(glyph) * 1000d / trueType.UnitsPerEm;
            // The writer records the face's advance to six decimal places. Unfamiliar width overrides use the full reader.
            if (glyph >= trueType.GlyphCount || widths[i] < 0 || Math.Abs(widths[i] - nominalWidth) > .000001)
                throw Invalid();
        }
        if (!cursor.TryCloseArray() || !cursor.TryCloseArray() || !cursor.AtEnd) throw Invalid();
        return compact is not null ? new(compact, widths, fontResourceOffset) :
            new(trueType!, cidToGid!, widths, fontResourceOffset);
    }

    private ManagedOpenTypeFace ReadTextTrueTypeFace(Dictionary<string, NativePdfValueRange> descriptor, bool byGlyphId = false,
        bool allowAppleTrueType = false)
    {
        byte[] sfnt = ReadFontStream(Required(descriptor, "FontFile2"), fontProgram: true);
        if (byGlyphId && sfnt.AsSpan().StartsWith("ttcf"u8))
            return ReadTextCollectionFace(sfnt, ReadName(Required(descriptor, "FontName")));
        if (!sfnt.AsSpan().StartsWith("\0\x01\0\0"u8) && !(allowAppleTrueType && sfnt.AsSpan().StartsWith("true"u8)))
            throw Invalid();
        if (!(byGlyphId ? ManagedOpenTypeFace.TryOpenForGlyphIds(sfnt, 0, out var face) : ManagedOpenTypeFace.TryOpen(sfnt, 0, out face)) ||
            face is null || !face.CanReadOutlines || face.IsVariable)
            throw Invalid();
        return face;
    }

    private ManagedOpenTypeFace ReadTextCollectionFace(byte[] sfnt, string name)
    {
        if (name.Length > 7 && name[6] == '+' && !name.AsSpan(0, 6).ContainsAnyExceptInRange('A', 'Z')) name = name[7..];
        int count = ManagedOpenTypeFace.CountFaces(sfnt);
        ManagedOpenTypeFace? match = null;
        for (int index = 0; index < count; index++)
        {
            _token.ThrowIfCancellationRequested();
            if (!ManagedOpenTypeFace.TryOpenForGlyphIds(sfnt, index, out var candidate) || candidate.PostScriptName != name)
                continue;
            if (match is not null || !candidate.CanReadOutlines || candidate.IsVariable) throw Invalid();
            match = candidate;
        }
        return match ?? throw Invalid();
    }

    private byte[] ReadFontStream(NativePdfValueRange value, bool fontProgram = false) =>
        ReadFontStream(ReadReference(value), fontProgram);

    private byte[] ReadFontStream(NativePdfReference reference, bool fontProgram = false)
    {
        if (_fontStreams.TryGetValue(reference, out var bytes)) return bytes;
        bytes = ReadDecodedStream(reference, fontProgram);
        _fontStreams.Add(reference, bytes);
        return bytes;
    }

    private Dictionary<string, NativePdfValueRange> ReadResourceGroup(Dictionary<string, NativePdfValueRange> resources, string name)
    {
        if (!resources.TryGetValue(name, out var value)) return new(StringComparer.Ordinal);
        var items = ReadDictionary(value);
        return items.Count <= 256 ? items : throw Invalid();
    }

    private Dictionary<string, NativePdfValueRange> ReadDictionary(NativePdfValueRange range)
    {
        var cursor = Cursor(range.Start, range.End);
        if (cursor.AtDictionary)
        {
            var fields = cursor.ReadDictionary();
            return cursor.AtEnd ? fields : throw Invalid();
        }
        var node = ReadObject(ReadReference(range));
        return node.Stream is null ? node.Fields : throw Invalid();
    }

    private (Dictionary<string, NativePdfValueRange> Fields, NativePdfValueRange? Stream) ReadObject(NativePdfReference reference)
    {
        var cursor = OpenEntry(GetEntry(reference));
        var fields = cursor.ReadDictionary();
        NativePdfValueRange? stream = cursor.TryKeyword("stream"u8)
            ? cursor.ReadStreamRange(ReadStreamLength(Required(fields, "Length"))) : null;
        cursor.ExpectKeyword("endobj"u8);
        if (!cursor.AtEnd) throw Invalid();
        return (fields, stream);
    }

    private byte[] ReadDecodedStream(NativePdfReference reference, bool fontProgram = false)
    {
        var node = ReadObject(reference);
        if (node.Stream is not { } stream || node.Fields.ContainsKey("F") ||
            stream.End - stream.Start > (fontProgram ? MaximumEmbeddedFontBytes : MaximumDecodedTextBytes))
            throw Invalid();
        return DecodeAuthorizedTextStream(reference, _input[stream.Start..stream.End], node.Fields, fontProgram);
    }

    private byte[] DecodeTextStream(ReadOnlyMemory<byte> encoded, Dictionary<string, NativePdfValueRange> fields, bool fontProgram)
    {
        string? first = null, second = null;
        bool array = false;
        if (fields.TryGetValue("Filter", out var filter))
        {
            var filters = OpenPageValue(filter, out bool indirect);
            if (!filters.TryKeyword("null"u8))
            {
                array = filters.Next == '[';
                if (array) filters.OpenArray();
                first = ReadStreamFilterName(ref filters);
                if (first is not ("ASCII85Decode" or "ASCIIHexDecode" or "FlateDecode")) throw Invalid();
                if (array && !filters.TryCloseArray())
                {
                    second = ReadStreamFilterName(ref filters);
                    if (first == "FlateDecode" || second != "FlateDecode" || !filters.TryCloseArray()) throw Invalid();
                }
            }
            FinishPageValue(ref filters, indirect);
        }
        ValidateTextDecodeParameters(fields, array, first, second);
        if (first is null)
        {
            AddDecodedLength(encoded.Length, fontProgram);
            return encoded.ToArray();
        }
        if (first == "FlateDecode") return DecodeFlateTextStream(encoded, fontProgram);
        return DecodeAsciiTextStream(encoded, first == "ASCII85Decode", second is not null, fontProgram);
    }

    private byte[] DecodeAsciiTextStream(ReadOnlyMemory<byte> encoded, bool ascii85, bool flate, bool fontProgram)
    {
        // ASCII85 can expand a single z into four bytes. Limit the intermediate stream
        // separately and account for the final output in the document-wide decoded budget.
        int limit = fontProgram ? MaximumEmbeddedFontBytes : MaximumDecodedTextBytes;
        int capacity = ascii85 ? Math.Min(limit, encoded.Length * 4) : (encoded.Length + 1) / 2;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            var destination = buffer.AsSpan(0, capacity);
            int length = ascii85 ? NativePdfAscii85.Decode(encoded.Span, destination, _token) :
                NativePdfAsciiHex.DecodeStream(encoded.Span, destination, _token);
            if (flate) return DecodeFlateTextStream(buffer.AsMemory(0, length), fontProgram);
            AddDecodedLength(length, fontProgram);
            return destination[..length].ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private string ReadStreamFilterName(ref NativePdfStructureCursor cursor)
    {
        if (!cursor.AtReference) return cursor.ReadName();
        var name = OpenEntry(GetEntry(cursor.ReadReference()));
        string value = name.ReadName();
        FinishPageValue(ref name, indirect: true);
        return value;
    }

    private void ValidateTextDecodeParameters(Dictionary<string, NativePdfValueRange> fields, bool array, string? first, string? second)
    {
        if (!fields.TryGetValue("DecodeParms", out var parameters)) return;
        var cursor = OpenPageValue(parameters, out bool indirect);
        if (!cursor.TryKeyword("null"u8))
        {
            if (first is null) throw Invalid();
            if (array) cursor.OpenArray();
            ReadParameters(ref cursor, first);
            if (second is not null) ReadParameters(ref cursor, second);
            if (array && !cursor.TryCloseArray()) throw Invalid();
        }
        FinishPageValue(ref cursor, indirect);

        void ReadParameters(ref NativePdfStructureCursor input, string filter)
        {
            if (input.TryKeyword("null"u8)) return;
            if (input.AtReference)
            {
                var value = OpenEntry(GetEntry(input.ReadReference()));
                if (!value.TryKeyword("null"u8)) CheckDictionary(value.ReadDictionary(), filter);
                FinishPageValue(ref value, indirect: true);
            }
            else CheckDictionary(input.ReadDictionary(), filter);
        }

        void CheckDictionary(Dictionary<string, NativePdfValueRange> values, string filter)
        {
            foreach (var (name, value) in values)
            {
                if (filter != "FlateDecode") throw Invalid();
                int number = ReadPageInteger(value);
                bool supported = name switch
                {
                    "Predictor" => number == 1,
                    "Colors" or "Columns" => number > 0,
                    "BitsPerComponent" => number is 1 or 2 or 4 or 8 or 16,
                    _ => false
                };
                if (!supported) throw Invalid();
            }
        }
    }

    private byte[] DecodeFlateTextStream(ReadOnlyMemory<byte> encoded, bool fontProgram)
    {
        if (encoded.Length < 4) throw Invalid();
        var header = encoded.Span;
        if ((header[0] & 15) != 8 || (header[0] >> 4) > 7 || (header[1] & 32) != 0 ||
            BinaryPrimitives.ReadUInt16BigEndian(header) % 31 != 0)
            throw Invalid();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16_384);
        try
        {
            byte[] decoded;
            try { decoded = Decode(zlib: true); }
            catch (InvalidDataException)
            {
                // PDFsharp can omit the Adler-32 trailer. Try the complete raw payload in
                // that case, which still rejects a bad or partial trailer and unfinished data.
                decoded = Decode(zlib: false);
            }
            AddDecodedLength(decoded.Length, fontProgram);
            return decoded;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

        byte[] Decode(bool zlib)
        {
            using var compressed = new NativePdfDeflatePayload(zlib ? encoded : encoded[2..]);
            using Stream inflater = zlib ? new ZLibStream(compressed, CompressionMode.Decompress) :
                new DeflateStream(compressed, CompressionMode.Decompress);
            using var decoded = new MemoryStream();
            try
            {
                long available = AvailableDecodedBytes(fontProgram);
                int count;
                while ((count = inflater.Read(buffer, 0, 16_384)) != 0)
                {
                    _token.ThrowIfCancellationRequested();
                    if (count > available - decoded.Length) throw Invalid();
                    WriteProtectedScratch(decoded, buffer.AsSpan(0, count));
                }
                if (compressed.Position != compressed.Length) throw Invalid();
                return decoded.ToArray();
            }
            finally { ClearSensitiveText(decoded); }
        }
    }

    private int AvailableDecodedBytes(bool fontProgram) => fontProgram
        ? Math.Min(MaximumEmbeddedFontBytes, MaximumDecodedFontBytes - _decodedFontBytes)
        : MaximumDecodedTextBytes - _decodedTextBytes;

    private void AddDecodedLength(int count, bool fontProgram)
    {
        if (count > AvailableDecodedBytes(fontProgram)) throw Invalid();
        if (fontProgram) _decodedFontBytes += count;
        else _decodedTextBytes += count;
    }
}
