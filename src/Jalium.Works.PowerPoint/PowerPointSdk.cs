using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>Counts presentation scenes recorded and reused by fixed-page layout and export.</summary>
public readonly record struct PresentationRenderStatistics(long RecordedPages, long ReusedPages,
    int RetainedPages, long EstimatedRetainedBytes);

/// <summary>Creates and opens presentation sessions for PowerPoint, including legacy PPT import, OpenDocument and JWORK files.</summary>
public static partial class PowerPointSdk
{
    public const string ThemeUri = "/Jalium.Works.PowerPoint;component/Themes/PowerPoint.jalxaml";

#if WORKS_JALIUM_UI
    /// <summary>Creates the default PowerPoint control theme for an initialized Jalium application.</summary>
    public static Jalium.UI.ResourceDictionary CreateTheme() => WorksTheme.Load(typeof(PowerPointEditor), ThemeUri);
#endif

    public static WorksSession Create() => WorksSdk.Create(DocumentKind.Presentation);
    public static WorksSession FromDocument(PresentationDocument document) => WorksSdk.FromDocument(document);

    /// <summary>Creates an independent editable presentation from the current revision of an open POTX or POTM template.</summary>
    public static WorksSession CreateFromTemplate(WorksSession template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new WorksSession(DocumentStore.CreatePresentationFromTemplate(template.GetEditorSession()));
    }

    /// <summary>Creates an independent editable presentation from a POTX or POTM file.</summary>
    public static Task<WorksSession> CreateFromTemplateAsync(string path, CancellationToken cancellationToken = default) =>
        WorksSdk.Guard(async () => new WorksSession(DocumentStore.CreatePresentationFromTemplate(
            await DocumentStore.OpenAsync(path, cancellationToken).ConfigureAwait(false))), "open");
    public static PresentationDocument GetDocument(WorksSession session, long? revision = null) =>
        ProductSession.Read<PresentationDocument>(session, revision);

    /// <summary>Prepares a printable deck revision for PDF output and DPI-controlled PNG pages without a UI or printer.</summary>
    public static PresentationPrintJob PreparePrint(WorksSession session, PresentationPrintOptions? options = null,
        long? revision = null, FixedPageSettings? environment = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return DocumentOutput.PreparePresentationPrint(session.GetSnapshot(revision), options, environment);
    }

    /// <summary>Inspects a fixed presentation revision without changing the document.</summary>
    public static Task<SlideInspectionPreview> InspectAsync(WorksSession session, double minimumImageDpi = 150,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var authority = session.GetEditorSession();
        var snapshot = session.GetSnapshot(revision);
        return Task.Run(() => SlideInspection.InspectAsync(authority, snapshot, session.Compatibility, minimumImageDpi, cancellationToken),
            cancellationToken);
    }

    /// <summary>Applies the selected cleanup operations against the previewed revision as one undoable edit.</summary>
    public static EditResult ApplyCleanup(WorksSession session, SlideCleanupPreview preview, Guid idempotencyKey, string actorId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        if (!preview.CanApply) throw new InvalidOperationException("预览没有完整的可应用修改。");
        if (!preview.BelongsTo(session.GetEditorSession()))
            throw new ArgumentException("清理预览来自另一个会话。", nameof(preview));
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, idempotencyKey, actorId, [new CleanPresentation(preview.Operations)]));
    }

    /// <summary>Reads the presentation session's fixed-page scene counters.</summary>
    public static PresentationRenderStatistics GetPageRenderStatistics(WorksSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var (recorded, reused, retained, estimatedBytes) = session.GetPresentationCache().Statistics;
        return new(recorded, reused, retained, estimatedBytes);
    }

    /// <summary>Inspects retained scene memory, reuse, evictions and invalidations in one presentation session.</summary>
    public static RenderCacheStatistics GetPageCacheStatistics(WorksSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.GetPresentationCache().CacheStatistics;
    }

    /// <summary>Applies new limits immediately. The default is 32 scenes and 48 MiB per session.</summary>
    public static void ConfigurePageCache(WorksSession session, RenderCacheBudget budget)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.GetPresentationCache().Configure(budget);
    }

    /// <summary>Releases cached scenes while keeping the document and active exports intact.</summary>
    public static void ClearPageCache(WorksSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.GetPresentationCache().Clear();
    }

    public static Task<WorksSession> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(path, cancellationToken), DocumentKind.Presentation);

    public static Task<WorksSession> OpenAsync(Stream input, WorksOpenOptions options, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(input, options, cancellationToken), DocumentKind.Presentation);

    public static Task<WorksSession> OpenProtectedAsync(string path, string password, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenProtectedAsync(path, password, cancellationToken), DocumentKind.Presentation);

    public static Task<WorksSession> OpenProtectedAsync(Stream input, WorksOpenOptions options, string password,
        CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenProtectedAsync(input, options, password, cancellationToken), DocumentKind.Presentation);
}
