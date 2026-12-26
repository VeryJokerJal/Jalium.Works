using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal delegate void DrawPageLabel(string text, FixedPageRect box, float size, uint color, bool bold);
internal sealed record VectorPage(double Width, double Height, Action<FixedPageCanvas, DrawPageLabel> Draw);

public static partial class DocumentOutput
{
    /// <summary>Streams editor-supplied vector pages through the same glyph, font and path pipeline as fixed Office pages.</summary>
    internal static PdfArtifact RenderVectorPdf(Guid id, string title, long revision, IEnumerable<VectorPage> pages,
        FixedPageSettings? settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        settings ??= FixedPageSettings.Capture();
        using var renderer = new PageRenderer(null, token, settings.CalculationTime, culture: settings.GetCulture())
            { FontAssets = settings.FontAssets };
        renderer.RegisterFontAssets();
        return renderer.DrawVectorPages(id, title, revision, pages);
    }

    private sealed partial class PageRenderer
    {
        internal PdfArtifact DrawVectorPages(Guid id, string title, long revision, IEnumerable<VectorPage> pages)
        {
            using var stream = new MemoryStream();
            var writer = new NativePdfWriter(title, $"Document {id:D}, revision {revision}");
            var fonts = new Dictionary<ManagedOpenTypeFace, NativePdfFont>();
            var images = new Dictionary<DecodedRaster, NativePdfImage>();
            foreach (var item in pages)
            {
                token.ThrowIfCancellationRequested();
                int number = NextPageNumber();
                var page = writer.AddPage(item.Width, item.Height);
                page.FillRectangle(new(0, 0, item.Width, item.Height), FixedPageColor.Pdf(FixedPageColor.White));
                var canvas = new PdfPageCanvas(writer, page, number, fonts, images, requireSubsets: !FontAssets.IsDefaultOrEmpty);
                item.Draw(canvas, (value, box, size, color, bold) => DrawVectorLabel(canvas, value, box, size, color, bold));
            }
            if (_pageCount == 0 || !writer.TryWrite(stream, 64 * 1024 * 1024, token, false))
                throw new InvalidDataException("无法输出矢量页面，请检查页数、字体和文件大小。");
            return new(revision, _pageCount, stream.ToArray());
        }

        private void DrawVectorLabel(FixedPageCanvas canvas, string value, FixedPageRect box, float size, uint color, bool bold)
        {
            if (value.Length == 0 || box.Width <= 0 || box.Height <= 0) return;
            canvas.Save();
            canvas.ClipRect(box);
            var lines = Lines([new TextPiece(value, null, size, color, bold)], box.Width, size).ToArray();
            float top = box.Top + Math.Max(0, (box.Height - lines.Sum(line => line.Height)) / 2);
            foreach (var line in lines)
            {
                if (top >= box.Bottom) break;
                DrawLine(canvas, line, box.Left, top, box.Width, ParagraphAlignment.Center);
                top += line.Height;
            }
            canvas.Restore();
        }
    }
}
