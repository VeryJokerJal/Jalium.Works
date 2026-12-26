using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal delegate float DrawPageLabel(string text, FixedPageRect box, float size, uint color, bool bold, bool centered = true);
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

    internal static async Task<PngPageReceipt> RenderVectorPngAsync(long revision, VectorPage page, Stream output,
        PngPageOptions options, FixedPageSettings? settings, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (options.PageNumber != 1) throw new ArgumentOutOfRangeException(nameof(options));
        token.ThrowIfCancellationRequested();
        settings ??= FixedPageSettings.Capture();
        using var renderer = new PageRenderer(null, token, settings.CalculationTime, culture: settings.GetCulture())
            { FontAssets = settings.FontAssets };
        renderer.RegisterFontAssets();
        return await renderer.DrawVectorPngAsync(revision, page, output, options).ConfigureAwait(false);
    }

    private sealed partial class PageRenderer
    {
        internal async Task<PngPageReceipt> DrawVectorPngAsync(long revision, VectorPage page, Stream output, PngPageOptions options)
        {
            PngPageWriter.ValidateOptions(options);
            var receipt = PngPageWriter.Prepare(revision, options, page.Width, page.Height);
            var drawing = new FixedPageRecording(token);
            DrawVectorPage(page, drawing);
            var source = new RecordedPngPage(drawing, receipt, PageBackground(options, FixedPageColor.White), page.Width, page.Height);
            using var raster = ReplayPageRaster(source, token);
            await PngPageWriter.WriteManagedAsync(output, receipt, raster.DrawTile, token).ConfigureAwait(false);
            return receipt;
        }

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
                DrawVectorPage(item, canvas);
            }
            if (_pageCount == 0 || !writer.TryWrite(stream, 64 * 1024 * 1024, token, preferFontSubsets: true))
                throw new InvalidDataException("无法输出矢量页面，请检查页数、字体和文件大小。");
            return new(revision, _pageCount, stream.ToArray());
        }

        private void DrawVectorPage(VectorPage page, FixedPageCanvas canvas) =>
            page.Draw(canvas, (value, box, size, color, bold, centered) =>
                DrawVectorLabel(canvas, value, box, size, color, bold, centered));

        private float DrawVectorLabel(FixedPageCanvas canvas, string value, FixedPageRect box, float size, uint color,
            bool bold, bool centered)
        {
            if (value.Length == 0 || box.Width <= 0 || box.Height <= 0) return 0;
            canvas.Save();
            canvas.ClipRect(box);
            var lines = Lines([new TextPiece(value, null, size, color, bold)], box.Width, size).ToArray();
            float top = centered ? box.Top + Math.Max(0, (box.Height - lines.Sum(line => line.Height)) / 2) : box.Top;
            foreach (var line in lines)
            {
                if (top >= box.Bottom) break;
                DrawLine(canvas, line, box.Left, top, box.Width, centered ? ParagraphAlignment.Center : ParagraphAlignment.Left);
                top += line.Height;
            }
            canvas.Restore();
            return top - box.Top;
        }
    }
}
