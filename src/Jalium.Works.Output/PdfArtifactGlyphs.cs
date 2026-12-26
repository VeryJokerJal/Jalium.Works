namespace Jalium.Works.Output;

/// <summary>Paints repeated table headers and phonetic guides without duplicating extracted text.</summary>
internal sealed class PdfArtifactGlyphs
{
    private const int MaximumSegments = 1_000_000;
    private readonly Dictionary<(ManagedOpenTypeFace Face, ushort Id), (NativePdfPath Path, int Count)> _outlines = [];
    private int _segments;

    internal void Draw(NativePdfPage page, ManagedOpenTypeFont font, ReadOnlySpan<NativePdfGlyph> glyphs, uint color)
    {
        if (color >> 24 == 0) return;
        bool colored = !font.Face.GetTable(0x434F4C52).IsEmpty;
        foreach (var glyph in glyphs)
        {
            page.Save();
            try
            {
                page.Transform(font.PlaceOutline(glyph.Id, (float)glyph.X, (float)glyph.Y));
                if (colored && font.Face.ReadColorLayers(glyph.Id, color) is { } layers)
                {
                    foreach (var layer in layers) Paint(layer.Id, layer.Color);
                }
                else Paint(glyph.Id, color);
            }
            finally { page.Restore(); }
        }

        void Paint(ushort id, uint ink)
        {
            if (ink >> 24 == 0) return;
            if (!_outlines.TryGetValue((font.Face, id), out var outline))
            {
                if (!WordGlyphPath.TryCreate(font.Face, id, 16_384, out var segments))
                    throw new InvalidDataException("无法读取辅助文字的字形轮廓。");
                _outlines.Add((font.Face, id), outline = (NativePdfPath.FromSegments(segments), segments.Length));
            }
            if (outline.Count == 0) return;
            if ((_segments += outline.Count) > MaximumSegments)
                throw new InvalidDataException("辅助文字的绘图超出固定版式预算。");
            page.Fill(outline.Path, FixedPageColor.Pdf(ink));
        }
    }
}
