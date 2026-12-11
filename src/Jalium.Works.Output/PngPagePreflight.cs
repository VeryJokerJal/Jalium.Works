using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>Describes the page and renderer prepared for the supplied document snapshot.</summary>
/// <remarks>The report retains geometry and renderer identity. Rendering prepares the page again before encoding.</remarks>
public sealed record PngPagePreflight(Guid DocumentId, PngPageOptions Options, PngPageReceipt Image,
    double PageWidth, double PageHeight, string RendererVersion)
{
    internal WeakReference<OfficeDocument>? Document { get; init; }
    internal WeakReference<object>? Context { get; init; }
    internal PngPageOptions? ApprovedOptions { get; init; }
}

public static partial class DocumentOutput
{
    /// <summary>Prepares one page without encoding or writing a PNG.</summary>
    public static Task<PngPagePreflight> PreflightPagePngAsync(DocumentSnapshot snapshot, PngPageOptions options,
        CancellationToken token = default) => PreflightPagePngAsync(snapshot, options, null, token);

    internal static async Task<PngPagePreflight> PreflightPagePngAsync(DocumentSnapshot snapshot, PngPageOptions options,
        PresentationPageCache? pages, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);
        var effective = options.CalculationTime is null ? options with { CalculationTime = DateTimeOffset.Now } : options;
        var result = await RenderPagePngCoreAsync(snapshot, null, effective, pages, null, token).ConfigureAwait(false);
        return CreatePngPreflight(snapshot, effective, result.Image, result.Width, result.Height, result.RendererVersion);
    }

    /// <summary>Writes a PNG after checking that the document and prepared page still match the approval.</summary>
    public static Task<PngPageReceipt> RenderPagePngWithPreflightAsync(DocumentSnapshot snapshot, Stream output,
        PngPagePreflight preflight, CancellationToken token = default) =>
        RenderPagePngWithPreflightAsync(snapshot, output, preflight, null, token);

    internal static async Task<PngPageReceipt> RenderPagePngWithPreflightAsync(DocumentSnapshot snapshot, Stream output,
        PngPagePreflight preflight, PresentationPageCache? pages, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(output);
        ValidatePngPreflightSnapshot(snapshot, preflight);
        return (await RenderPagePngCoreAsync(snapshot, output, preflight.Options, pages, null, token, preflight)
            .ConfigureAwait(false)).Image;
    }

    /// <summary>Checks the approved page before opening a temporary file for atomic PNG export.</summary>
    public static Task<PngPageReceipt> ExportPagePngWithPreflightAsync(DocumentSnapshot snapshot, string path,
        PngPagePreflight preflight, bool overwrite = false, CancellationToken token = default) =>
        ExportPagePngWithPreflightAsync(snapshot, path, preflight, overwrite, null, token);

    internal static async Task<PngPageReceipt> ExportPagePngWithPreflightAsync(DocumentSnapshot snapshot, string path,
        PngPagePreflight preflight, bool overwrite, PresentationPageCache? pages, CancellationToken token)
    {
        ValidatePngPreflightSnapshot(snapshot, preflight);
        string target = Path.GetFullPath(path);
        return (await RenderPagePngCoreAsync(snapshot, null, preflight.Options, pages, null, token, preflight, (target, overwrite))
            .ConfigureAwait(false)).Image;
    }

    internal static PngPagePreflight CreatePngPreflight(DocumentSnapshot snapshot, PngPageOptions effectiveOptions,
        PngPageReceipt image, double width, double height, string rendererVersion, object? context = null) =>
        new(snapshot.Document.Id, effectiveOptions, image, width, height, rendererVersion)
        {
            Document = new(snapshot.Document),
            Context = context is null ? null : new(context),
            ApprovedOptions = effectiveOptions
        };

    internal static void ValidatePngPreflightSnapshot(DocumentSnapshot snapshot, PngPagePreflight preflight,
        object? context = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(preflight);
        if (preflight.Document is not { } binding || !binding.TryGetTarget(out var document) ||
            !ReferenceEquals(document, snapshot.Document) || preflight.DocumentId != snapshot.Document.Id ||
            preflight.Image?.Revision != snapshot.Revision || !MatchesPngContext(preflight.Context, context) ||
            preflight.ApprovedOptions is not { } approved || approved != preflight.Options ||
            (approved.CalculationTime is { } time && !time.EqualsExact(preflight.Options.CalculationTime.GetValueOrDefault())))
            throw PngPreflightChanged();
    }

    private static bool MatchesPngContext(WeakReference<object>? binding, object? context) => binding is null
        ? context is null : binding.TryGetTarget(out var source) && ReferenceEquals(source, context);

    internal static void ValidatePngPreflightRender(PngPagePreflight? preflight, PngPageReceipt image, double width,
        double height, string rendererVersion)
    {
        if (preflight is not null && (preflight.Image != image || preflight.PageWidth != width ||
            preflight.PageHeight != height || preflight.RendererVersion != rendererVersion))
            throw PngPreflightChanged();
    }

    private static EditConflictException PngPreflightChanged() =>
        new("文档、PNG 设置或渲染页面已变化。请重新检查并确认导出。");
}
