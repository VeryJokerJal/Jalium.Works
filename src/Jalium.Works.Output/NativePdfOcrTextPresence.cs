using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    internal static bool TryReadOcrTextPresence(ReadOnlyMemory<byte> bytes, IReadOnlySet<int> selectedPages,
        int expectedPageCount, [NotNullWhen(true)] out HashSet<int>? pagesWithText, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        pagesWithText = null;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            var document = new NativePdfStructure(bytes, token, allowPageUnits: true);
            var metadata = document.Read();
            if (metadata.Pages.Length != expectedPageCount ||
                selectedPages.Any(number => number < 1 || number > expectedPageCount)) return false;
            var found = new HashSet<int>();
            foreach (int page in selectedPages)
            {
                token.ThrowIfCancellationRequested();
                var program = document.ReadProgram(document._pageReferences[page - 1], clip: null,
                    allowAdvancingFonts: true, inspectOcrText: true);
                if (program?.ReadOcrTextPresence() == true) found.Add(page);
            }
            pagesWithText = found;
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
    }

    private NativePdfTextFont ReadOcrLayerFont(Dictionary<string, NativePdfValueRange> font, NativePdfUnicodeMap unicode)
    {
        var (first, widths) = ReadDeclaredSimpleTextWidths(font);
        if (first != 1 || widths.Length > 254 || widths.Any(width => width != 1000) ||
            ReadBox(Required(font, "FontBBox")) != new NativePdfBox(0, -200, 1000, 800) ||
            ReadFormMatrix(Required(font, "FontMatrix")) != new NativePdfTextMatrix(.001, 0, 0, .001, 0, 0) ||
            ReadDictionary(Required(font, "Resources")).Count != 0) throw Invalid();
        var mappings = unicode.FixedWidth(1);
        if (mappings.Count != widths.Length) throw Invalid();
        var encoding = ReadDictionary(Required(font, "Encoding"));
        if (ReadName(Required(encoding, "Type")) != "Encoding" || encoding.Count != 2) throw Invalid();
        var differences = OpenPageValue(Required(encoding, "Differences"), out bool indirect);
        differences.OpenArray();
        if (differences.ReadUnsigned() != 1) throw Invalid();
        var procedures = ReadDictionary(Required(font, "CharProcs"));
        var metricsGlyph = ReadReference(Required(procedures, ".notdef"));
        if (procedures.Count != widths.Length + 1 ||
            !ReadDecodedStream(metricsGlyph).AsSpan().SequenceEqual("1000 0 0 -200 1000 800 d1\n"u8)) throw Invalid();
        for (int code = 1; code <= widths.Length; code++)
        {
            string glyph = "g" + code.ToString("X2", CultureInfo.InvariantCulture);
            if (!mappings.ContainsKey((ushort)code) || differences.ReadName() != glyph ||
                ReadReference(Required(procedures, glyph)) != metricsGlyph) throw Invalid();
        }
        if (!differences.TryCloseArray()) throw Invalid();
        FinishPageValue(ref differences, indirect);
        return new(unicode, Simple: new(first, widths, null, null), IsOcrLayerFont: true);
    }
}
