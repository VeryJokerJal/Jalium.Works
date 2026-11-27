using System.Globalization;
using System.Text;
using Jalium.Works.Output;

namespace Jalium.Works.Pdf;

internal static partial class PdfOcrLayer
{
    private static NativePdfOcrPageLayer WriteManagedPage(PdfOcrPage result, NativePdfPageMetadata frame,
        IReadOnlySet<string> existingFonts, NativePdfOcrObjects objects, ref int characters, CancellationToken token)
    {
        var layer = BuildPageLayer(result, new(frame.CropBox, frame.Rotation), existingFonts.Contains, ref characters, token);
        int procedure = objects.AddStream(GlyphProcedure);
        var fonts = new Dictionary<string, int>(layer.FontNames.Count, StringComparer.Ordinal);
        for (int offset = 0; offset < layer.Runes.Count; offset += CharactersPerFont)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(CharactersPerFont, layer.Runes.Count - offset);
            int mapping = objects.AddStream(UnicodeMap(layer.Runes, offset, count));
            fonts.Add(layer.FontNames[offset / CharactersPerFont], objects.AddObject(ManagedFont(procedure, count, mapping)));
        }
        return new(objects.AddStream(layer.Commands), fonts);
    }

    private static string ManagedFont(int procedure, int count, int mapping)
    {
        var font = new StringBuilder("<< /Type /Font /Subtype /Type3 /FontBBox [0 -200 1000 800] /FontMatrix [.001 0 0 .001 0 0]");
        font.Append(CultureInfo.InvariantCulture, $" /FirstChar 1 /LastChar {count} /Resources <<>> /ToUnicode {mapping} 0 R");
        font.Append(CultureInfo.InvariantCulture, $" /CharProcs << /.notdef {procedure} 0 R");
        for (int code = 1; code <= count; code++) font.Append(CultureInfo.InvariantCulture, $" /g{code:X2} {procedure} 0 R");
        font.Append(" >> /Encoding << /Type /Encoding /Differences [1");
        for (int code = 1; code <= count; code++) font.Append(CultureInfo.InvariantCulture, $" /g{code:X2}");
        font.Append("] >> /Widths [1000");
        for (int code = 1; code < count; code++) font.Append(" 1000");
        return font.Append("] >>").ToString();
    }
}
