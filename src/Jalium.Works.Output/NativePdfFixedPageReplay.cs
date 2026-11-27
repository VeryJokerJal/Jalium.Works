using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    internal static bool TryReadFixedPageReplayPages(ReadOnlyMemory<byte> bytes, int expectedPages,
        out ImmutableArray<NativePdfTextSearchPage> pages, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        pages = default;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            var document = new NativePdfStructure(bytes, token);
            var metadata = document.Read();
            if (metadata.Pages.Length != expectedPages) return false;
            var result = ImmutableArray.CreateBuilder<NativePdfTextSearchPage>(expectedPages);
            int glyphCount = 0;
            for (int index = 0; index < metadata.Pages.Length; index++)
            {
                var frame = metadata.Pages[index];
                if (frame.Rotation != 0 || frame.MediaBox != frame.CropBox || frame.MediaBox is not { Left: 0, Bottom: 0 })
                    return false;
                // The replay digest records the original glyph stream even inside a rotated or curved clip.
                var glyphs = document.ReadProgram(document._pageReferences[index], null, recordReplayLayout: true)?.ReadGlyphs() ?? [];
                glyphCount += glyphs.Count;
                if (glyphCount > 250_000) return false;
                result.Add(new(frame, glyphs));
            }
            pages = result.MoveToImmutable();
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
    }
}
