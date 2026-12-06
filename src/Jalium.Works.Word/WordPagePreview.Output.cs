using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

public sealed partial class WordPagePreview
{
    /// <summary>Renders a searchable PDF of this frozen page layout.</summary>
    public Task<PdfArtifact> RenderPdfAsync(string title, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        return Task.Run(() => DocumentOutput.RenderWordPreviewPdf(_snapshot, _culture, PageCount, title, cancellationToken, _showHiddenText),
            cancellationToken);
    }

    /// <summary>Writes a physical page of this frozen layout as PNG. Clip coordinates are in paper points.</summary>
    public Task<PngPageReceipt> RenderPagePngAsync(Stream output, PngPageOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        if (!output.CanWrite) throw new ArgumentException("输出流需要可写。", nameof(output));
        PngPageWriter.ValidateOptions(options);
        ValidatePageNumber(options.PageNumber);
        return UsePageAsync(options.PageNumber, (page, token) =>
            DocumentOutput.WriteWordPreviewPngAsync(output, page.Scene, Revision, options, token), cancellationToken);
    }

    /// <summary>Saves a physical page PNG after the complete output has been written.</summary>
    public Task<PngPageReceipt> ExportPagePngAsync(string path, PngPageOptions options, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        AtomicFile.WriteAsync(path, overwrite, (output, token) => RenderPagePngAsync(output, options, token), cancellationToken);

    internal Task<DecodedRaster> RenderPrintPageAsync(int pageNumber, int maximumWidth, int maximumHeight,
        CancellationToken cancellationToken)
    {
        ValidatePageNumber(pageNumber);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumHeight, 1);
        return UsePageAsync(pageNumber, (page, token) =>
        {
            var scene = page.Scene;
            double dpi = PrintDpi(scene.Width, scene.Height, maximumWidth, maximumHeight);
            return Task.FromResult(DocumentOutput.RasterizeWordPreviewPage(scene, Revision, pageNumber, dpi, token));
        }, cancellationToken);
    }

    internal static double PrintDpi(double width, double height, int maximumWidth, int maximumHeight) =>
        Math.Min(600, Math.Min(maximumWidth * 72d / width, maximumHeight * 72d / height));
}
