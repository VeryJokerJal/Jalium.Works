using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Pdf;

public static partial class PdfSdk
{
    /// <summary>Checks a source PDF page's visible dimensions, renderer, crop and pixel budget.</summary>
    /// <param name="session">The PDF session that owns the source revision.</param>
    /// <param name="options">Page, DPI, background and optional visible-page rectangle in points.</param>
    /// <param name="revision">The source revision, or the current revision if omitted.</param>
    /// <param name="cancellationToken">Cancels authorization and page preparation.</param>
    /// <param name="authorization">The live authorization for an encrypted source revision.</param>
    public static Task<PngPagePreflight> PreflightPagePngAsync(WorksSession session, PngPageOptions options,
        long? revision = null, CancellationToken cancellationToken = default, PdfReadAccess? authorization = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Start(token => PreflightSourcePagePngAsync(RequirePdfSnapshot(session, revision), options, authorization, token),
            cancellationToken, "render-png");
    }

    /// <summary>Writes the approved PDF revision's page to a writable PNG stream.</summary>
    public static Task<PngPageReceipt> RenderPagePngWithPreflightAsync(WorksSession session, Stream output,
        PngPagePreflight preflight, CancellationToken cancellationToken = default, PdfReadAccess? authorization = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(output);
        return session.Start(token => WriteSourcePagePngAsync(GetPngSnapshot(session, preflight), preflight,
            authorization, output, null, false, token), cancellationToken, "render-png");
    }

    /// <summary>Checks the approved PDF revision and atomically publishes a PNG file.</summary>
    public static Task<PngPageReceipt> ExportPagePngWithPreflightAsync(WorksSession session, string path,
        PngPagePreflight preflight, bool overwrite = false, CancellationToken cancellationToken = default,
        PdfReadAccess? authorization = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Start(token =>
        {
            var snapshot = GetPngSnapshot(session, preflight);
            string target = Path.GetFullPath(path);
            if (session.GetEditorSession().Path is { } source && string.Equals(Path.GetFullPath(source), target,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("请为 PNG 选择与源 PDF 不同的路径。", nameof(path));

            return ExportSourcePagePngWithPreflightAsync(snapshot, target, preflight, overwrite, authorization, token);
        }, cancellationToken, "render-png");
    }

    internal static async Task<(double Width, double Height)> GetSourcePngPageSizeAsync(DocumentSnapshot snapshot,
        int pageNumber, PdfReadAccess? authorization, CancellationToken token)
    {
        PngPageWriter.ValidateOptions(new(pageNumber));
        using var page = await OpenSourcePngPageAsync(snapshot, pageNumber, authorization, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (page.Width, page.Height);
    }

    internal static async Task<PngPagePreflight> PreflightSourcePagePngAsync(DocumentSnapshot snapshot,
        PngPageOptions options, PdfReadAccess? authorization, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        PngPageWriter.ValidateOptions(options);
        using var page = await OpenSourcePngPageAsync(snapshot, options.PageNumber, authorization, token).ConfigureAwait(false);
        var image = GetPngReceipt(snapshot.Revision, options, page);
        token.ThrowIfCancellationRequested();
        return DocumentOutput.CreatePngPreflight(snapshot, options, image, page.Width, page.Height,
            page.RendererVersion, authorization);
    }

    internal static Task<PngPageReceipt> ExportSourcePagePngWithPreflightAsync(DocumentSnapshot snapshot, string path,
        PngPagePreflight preflight, bool overwrite, PdfReadAccess? authorization, CancellationToken token) =>
        WriteSourcePagePngAsync(snapshot, preflight, authorization, null, path, overwrite, token);

    private static DocumentSnapshot GetPngSnapshot(WorksSession session, PngPagePreflight preflight)
    {
        ArgumentNullException.ThrowIfNull(preflight);
        if (preflight.DocumentId != session.DocumentId || preflight.Image is not { } image)
            throw new EditConflictException("PNG 预检与当前 PDF 不匹配，请重新检查导出页面。");
        return RequirePdfSnapshot(session, image.Revision);
    }

    private static async Task<PngPageReceipt> WriteSourcePagePngAsync(DocumentSnapshot snapshot, PngPagePreflight preflight,
        PdfReadAccess? authorization, Stream? output, string? path, bool overwrite, CancellationToken token)
    {
        DocumentOutput.ValidatePngPreflightSnapshot(snapshot, preflight, authorization);
        if (output is { CanWrite: false }) throw new ArgumentException("输出流需要可写。", nameof(output));
        var options = preflight.Options;
        using var page = await OpenSourcePngPageAsync(snapshot, options.PageNumber, authorization, token).ConfigureAwait(false);
        var image = GetPngReceipt(snapshot.Revision, options, page);
        DocumentOutput.ValidatePngPreflightRender(preflight, image, page.Width, page.Height, page.RendererVersion);
        token.ThrowIfCancellationRequested();

        return output is not null
            ? await WriteAsync(output, token).ConfigureAwait(false)
            : await AtomicFile.WriteAsync(path!, overwrite, WriteAsync, token).ConfigureAwait(false);

        async Task<PngPageReceipt> WriteAsync(Stream stream, CancellationToken cancellation)
        {
            await PngPageWriter.WriteRasterAsync(stream, image,
                (tile, rgba, request) => page.RenderAsync(tile, rgba, options.Background, request), cancellation).ConfigureAwait(false);
            return image;
        }
    }

    private static PngPageReceipt GetPngReceipt(long revision, PngPageOptions options, PdfPngPage page)
    {
        var image = PngPageWriter.Prepare(revision, options, page.Width, page.Height);
        PngPageWriter.ValidateRasterGrid(image);
        return image;
    }

    private static async Task<PdfPngPage> OpenSourcePngPageAsync(DocumentSnapshot snapshot, int pageNumber,
        PdfReadAccess? authorization, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (snapshot.Document is not PdfDocument pdf) throw new ArgumentException("当前文档不是 PDF。", nameof(snapshot));
        using var unprotected = authorization is null
            ? await PdfReadAccess.OpenAsync(pdf.Bytes, null, token, snapshot.Revision).ConfigureAwait(false)
            : null;
        var access = authorization ?? unprotected!;
        string? password = access.ReadPageRasterPassword(pdf.Bytes, snapshot.Revision);
        if (pageNumber > access.Info.PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageNumber), "指定的 PDF 页面不存在。");
        return await PdfPngPage.OpenAsync(pdf.Bytes, pageNumber, password, token).ConfigureAwait(false);
    }
}
