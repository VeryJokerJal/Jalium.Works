using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Pdf;

/// <summary>Opens and composes fixed-layout PDF documents.</summary>
public static partial class PdfSdk
{
    public const string ThemeUri = "/Jalium.Works.Pdf;component/Themes/Pdf.jalxaml";

#if WORKS_JALIUM_UI
    /// <summary>Creates the default PDF control theme for an initialized Jalium application.</summary>
    public static Jalium.UI.ResourceDictionary CreateTheme() => WorksTheme.Load(typeof(PdfReader), ThemeUri);
#endif

    /// <summary>Adds reviewed OCR text to pages without a text layer in a separate unsigned PDF.</summary>
    public static Task<PdfDocument> CreateOcrSearchableCopyAsync(WorksSession session, IEnumerable<PdfOcrPage> recognizedPages,
        long? revision = null, CancellationToken cancellationToken = default) =>
        PdfOcrLayer.WriteAsync(GetDocument(session, revision), recognizedPages, cancellationToken);

    /// <summary>Builds a new, flattened PDF by replacing the selected pixels in each page raster.
    /// The supplied renderer must render the source revision. Source metadata and interactive objects are discarded.</summary>
    public static Task<PdfDocument> CreateRedactedCopyAsync(WorksSession session, ImmutableArray<PdfRedactionRegion> regions,
        PdfRedactionRenderer renderer, int dpi = PdfRedaction.DefaultDpi, IProgress<PdfRedactionProgress>? progress = null,
        long? revision = null, CancellationToken cancellationToken = default) =>
        PdfRedaction.WriteAsync(GetDocument(session, revision), regions, renderer, dpi, progress, cancellationToken);

    public static WorksSession FromDocument(PdfDocument document) => WorksSdk.FromDocument(document);
    public static PdfDocument GetDocument(WorksSession session, long? revision = null) => ProductSession.Read<PdfDocument>(session, revision);

    public static Task<WorksSession> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(path, cancellationToken), DocumentKind.Pdf);

    public static Task<WorksSession> OpenAsync(Stream input, WorksOpenOptions options, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(input, options, cancellationToken), DocumentKind.Pdf);

    /// <summary>Authorizes reading of the selected encrypted revision. The session continues to store the original PDF bytes.</summary>
    public static Task<PdfReadAccess> AuthorizeAsync(WorksSession session, ReadOnlyMemory<char> password, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = RequirePdfSnapshot(session, revision);
        return PdfReadAccess.OpenAsync(((PdfDocument)snapshot.Document).Bytes, password, cancellationToken, snapshot.Revision);
    }

    /// <summary>Recovers an editable text document and page-level fidelity evidence for an unprotected PDF revision.</summary>
    public static Task<PdfTextRecoveryResult> RecoverTextAsync(WorksSession session, PdfTextRecoveryOptions? options = null,
        IProgress<int>? progress = null, long? revision = null, CancellationToken cancellationToken = default) =>
        DocumentOutput.RecoverPdfTextAsync(RequirePdfSnapshot(session, revision), options, progress, cancellationToken);

    /// <summary>Finds native text and reports exact match geometry in the visible page's normalized coordinates.</summary>
    public static Task<PdfTextSearchReport> SearchTextAsync(WorksSession session, string query, long? revision = null,
        CancellationToken cancellationToken = default) =>
        DocumentOutput.SearchPdfTextAsync(((PdfDocument)RequirePdfSnapshot(session, revision).Document).Bytes, query, cancellationToken);

    /// <summary>Reads selectable native text and visible geometry from a one-based page of the requested PDF revision.</summary>
    public static Task<PdfTextPage> ReadTextPageAsync(WorksSession session, int pageNumber, long? revision = null,
        CancellationToken cancellationToken = default, PdfReadAccess? authorization = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Start(async token =>
        {
            var snapshot = RequirePdfSnapshot(session, revision);
            var bytes = ((PdfDocument)snapshot.Document).Bytes;
            if (authorization is not null)
                return await authorization.ReadTextPageAsync(bytes, snapshot.Revision, pageNumber, token).ConfigureAwait(false);
            using var access = await PdfReadAccess.OpenAsync(bytes, null, token, snapshot.Revision).ConfigureAwait(false);
            return await access.ReadTextPageAsync(pageNumber, token).ConfigureAwait(false);
        }, cancellationToken, "pdf-text-page");
    }

    /// <summary>Checks the selected PDF revision against PDF/A-2b or PDF/UA-1 using a local veraPDF installation.</summary>
    public static Task<PdfValidationReport> ValidateConformanceAsync(WorksSession session, PdfValidationProfile profile,
        PdfValidationOptions validator, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Start(token => DocumentOutput.ValidatePdfAsync(GetDocument(session, revision).Bytes, profile, validator, token),
            cancellationToken, "pdf-conformance");
    }

    /// <summary>Exports a Word, Excel, or PowerPoint revision as PDF/A-2b only after it passes local veraPDF validation.</summary>
    public static Task<PdfArchiveExportResult> ExportArchiveAsync(WorksSession session, string title, string path,
        PdfValidationOptions validator, bool overwrite = false, bool allowLoss = false, FixedPageSettings? settings = null, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Start(token =>
        {
            if (!allowLoss && session.Compatibility.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
                throw new CompatibilityException(new SavePreview(DocumentFormat.Pdf, session.Compatibility));
            return DocumentOutput.ExportPdfArchiveAsync(session.GetSnapshot(revision), title, path, validator, overwrite, settings, token);
        }, cancellationToken, "pdf-archive");
    }

    /// <summary>Exports a Word revision with semantic tags and checks PDF/UA-1 using a local validator before writing.</summary>
    public static Task<PdfTaggedExportResult> ExportTaggedAsync(WorksSession session, string title, string path,
        string language, PdfValidationOptions validator, bool overwrite = false, bool allowLoss = false, FixedPageSettings? settings = null,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Start(token =>
        {
            if (!allowLoss && session.Compatibility.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
                throw new CompatibilityException(new SavePreview(DocumentFormat.Pdf, session.Compatibility));
            return DocumentOutput.ExportTaggedPdfAsync(session.GetSnapshot(revision), title, path, language, validator, overwrite, settings, token);
        }, cancellationToken, "pdf-conformance");
    }

    private static DocumentSnapshot RequirePdfSnapshot(WorksSession session, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        return snapshot.Document is PdfDocument ? snapshot
            : throw WorksSdk.Error("DOCUMENT_KIND_MISMATCH", "snapshot", "当前会话不是 PDF 文档。", "使用 PDF 会话执行此操作。");
    }

    /// <summary>Creates an AES-encrypted copy of an unsigned, unprotected PDF.</summary>
    public static Task<PdfDocument> ProtectCopyAsync(WorksSession session, ReadOnlyMemory<char> userPassword,
        ReadOnlyMemory<char> ownerPassword, PdfProtectionOptions? options = null, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfProtection.WriteAsync(GetDocument(session, revision), userPassword, ownerPassword, options ?? new(), cancellationToken);

#if WORKS_JALIUM_UI
    /// <summary>Builds a flattened, redacted copy using the platform renderer from the PDF reader.</summary>
    public static Task<PdfDocument> CreateRedactedCopyAsync(WorksSession session, ImmutableArray<PdfRedactionRegion> regions,
        int dpi = PdfRedaction.DefaultDpi, IProgress<PdfRedactionProgress>? progress = null, long? revision = null,
        CancellationToken cancellationToken = default) =>
        CreatePlatformRedactedCopyAsync(GetDocument(session, revision), regions, dpi, progress, cancellationToken);

    internal static async Task<PdfDocument> CreatePlatformRedactedCopyAsync(PdfDocument source, ImmutableArray<PdfRedactionRegion> regions,
        int dpi, IProgress<PdfRedactionProgress>? progress, CancellationToken cancellationToken)
    {
        FixedPdfPages? pages = null;
        try
        {
            return await PdfRedaction.WriteAsync(source, regions, Render, dpi, progress, cancellationToken).ConfigureAwait(false);
        }
        finally { pages?.Dispose(); }

        async ValueTask<ReadOnlyMemory<byte>> Render(PdfDocument document, PdfRedactionRenderRequest request, CancellationToken token)
        {
            pages ??= await FixedPdfPages.OpenAsync(document.Bytes, token).ConfigureAwait(false);
            return await pages.RenderExportPngAsync(request.PageNumber - 1, request.WidthPoints, request.HeightPoints,
                request.PixelWidth, request.PixelHeight, token).ConfigureAwait(false);
        }
    }

#endif

#if WINDOWS
    /// <summary>Returns the OCR languages available on this Windows system.</summary>
    public static ImmutableArray<PdfOcrLanguage> GetOcrLanguages() => WindowsPdfOcr.GetLanguages();

    /// <summary>Recognizes a one-based page of an unprotected PDF without changing the original bytes.</summary>
    public static async Task<PdfOcrPage> RecognizePageAsync(WorksSession session, int pageNumber, string? languageTag = null,
        PdfOcrRotation rotation = PdfOcrRotation.None, long? revision = null, CancellationToken cancellationToken = default)
    {
        using var access = await PdfReadAccess.OpenAsync(GetDocument(session, revision).Bytes, null, cancellationToken).ConfigureAwait(false);
        return await access.RecognizePageAsync(pageNumber, languageTag, rotation, cancellationToken).ConfigureAwait(false);
    }
#endif

    /// <summary>Reads the internal page destinations, document outline, and named destinations in the selected revision.</summary>
    public static Task<PdfNavigation> ReadNavigationAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfNavigationReader.ReadAsync(GetDocument(session, revision), cancellationToken);

    /// <summary>Reads the visible links on a one-based page of an unprotected PDF revision.</summary>
    public static async Task<ImmutableArray<PdfPageLink>> ReadPageLinksAsync(WorksSession session, int pageNumber,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        using var access = await PdfReadAccess.OpenAsync(GetDocument(session, revision).Bytes, null, cancellationToken).ConfigureAwait(false);
        return await access.ReadPageLinksAsync(pageNumber, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates PDF byte ranges and supported detached signatures, and checks the local certificate chain offline.</summary>
    public static Task<PdfSignatureReport> ValidateSignaturesAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfSignatureValidator.CheckAsync(GetDocument(session, revision), cancellationToken);

    /// <summary>Reads the supported markups on a one-based page. Positions are fractions of the rotated crop box.</summary>
    public static Task<PdfPageAnnotations> ReadAnnotationsAsync(WorksSession session, int pageNumber, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfAnnotationFile.ReadAsync(GetDocument(session, revision), pageNumber, cancellationToken);

    /// <summary>Applies an annotation edit to a new PDF. The source revision and its original bytes are kept.</summary>
    public static Task<PdfDocument> EditAnnotationsAsync(WorksSession session, PdfAnnotationEdit edit, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfAnnotationFile.EditAsync(GetDocument(session, revision), edit, cancellationToken);

    /// <summary>Finds supported direct text runs and images on one page of an unsigned PDF revision.</summary>
    public static Task<PdfContentReport> ReadPageContentAsync(WorksSession session, int pageNumber, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfPageContentEdit.ReadAsync(GetDocument(session, revision), pageNumber, cancellationToken);

    /// <summary>Rewrites one page operation in an independent PDF copy using a region from the same revision.</summary>
    public static Task<PdfDocument> ReplacePageContentAsync(WorksSession session, PdfContentReplacement replacement, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfPageContentEdit.WriteAsync(GetDocument(session, revision), replacement, cancellationToken);

    /// <summary>Reads native AcroForm fields, widget locations, and restrictions for the selected PDF revision.</summary>
    public static Task<PdfFormReport> ReadFormAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfFormFile.ReadAsync(GetDocument(session, revision), cancellationToken);

    /// <summary>Fills a set of AcroForm fields atomically in an independent PDF copy.</summary>
    public static Task<PdfDocument> FillFormAsync(WorksSession session, ImmutableArray<PdfFormEdit> edits, long? revision = null,
        CancellationToken cancellationToken = default) =>
        PdfFormFile.FillAsync(GetDocument(session, revision), edits, cancellationToken);

    public static Task<PdfPageComposition> ComposePagesAsync(ImmutableArray<PdfDocument> sources, ImmutableArray<PdfPagePlacement> pages,
        string title, bool allowLoss = false, CancellationToken cancellationToken = default) =>
        WorksSdk.ComposePdfPagesAsync(sources, pages, title, allowLoss, cancellationToken);
}
