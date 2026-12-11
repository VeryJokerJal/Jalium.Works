using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public enum WorksheetPrintScope { Workbook, Worksheets, Selection }

/// <summary>Selects the visible worksheets or cell areas to print from a workbook revision.</summary>
public sealed record WorksheetPrintOptions
{
    public WorksheetPrintScope Scope { get; init; }
    /// <summary>The selected visible worksheet IDs. Selection uses one grid worksheet.</summary>
    public ImmutableArray<Guid> SheetIds { get; init; }
    /// <summary>Cell areas in the selected worksheet. Overlapping cells are printed once.</summary>
    public ImmutableArray<CellRange> Selection { get; init; }
}

/// <summary>One physical page, with its source sheet and paper size in points.</summary>
public sealed record WorksheetPrintPage(int Number, Guid SheetId, string SheetName, double Width, double Height);

/// <summary>A frozen workbook print plan used by preview, printer, PDF and PNG output.</summary>
public sealed class WorksheetPrintJob
{
    internal WorksheetPrintJob(DocumentSnapshot snapshot, WorksheetPrintOptions options, FixedPageSettings environment,
        ImmutableArray<WorksheetPrintPage> pages)
    {
        Snapshot = snapshot;
        Options = options;
        Environment = environment;
        Pages = pages;
    }

    internal DocumentSnapshot Snapshot { get; }
    public long Revision => Snapshot.Revision;
    public WorksheetPrintOptions Options { get; }
    public FixedPageSettings Environment { get; }
    public ImmutableArray<WorksheetPrintPage> Pages { get; }
    public int PageCount => Pages.Length;

    /// <summary>Renders a searchable PDF with the job's physical page order and paper sizes.</summary>
    public Task<PdfArtifact> RenderPdfAsync(string title, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        return DocumentOutput.RenderWorksheetPrintPdfAsync(this, title, cancellationToken);
    }

    public async Task<PdfArtifact> ExportPdfAsync(string title, string path, bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        string destination = Path.GetFullPath(path);
        var pdf = await RenderPdfAsync(title, cancellationToken).ConfigureAwait(false);
        await AtomicFile.WriteAsync(destination, pdf.Bytes, overwrite, cancellationToken).ConfigureAwait(false);
        return pdf;
    }

    /// <summary>Prepares one printed page and checks its requested PNG geometry and budget.</summary>
    public Task<PngPagePreflight> PreflightPagePngAsync(PngPageOptions options, CancellationToken cancellationToken = default) =>
        DocumentOutput.PreflightWorksheetPrintPngAsync(this, PngOptions(options), cancellationToken);

    public Task<PngPageReceipt> RenderPagePngAsync(Stream output, PngPageOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        return DocumentOutput.RenderWorksheetPrintPngAsync(this, PngOptions(options), output, null, null, cancellationToken);
    }

    public Task<PngPageReceipt> RenderPagePngWithPreflightAsync(Stream output, PngPagePreflight preflight,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        DocumentOutput.ValidatePngPreflightSnapshot(Snapshot, preflight, this);
        return DocumentOutput.RenderWorksheetPrintPngAsync(this, preflight.Options, output, null, preflight, cancellationToken);
    }

    public Task<PngPageReceipt> ExportPagePngAsync(string path, PngPageOptions options, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        DocumentOutput.RenderWorksheetPrintPngAsync(this, PngOptions(options), null, (Path.GetFullPath(path), overwrite),
            null, cancellationToken);

    public Task<PngPageReceipt> ExportPagePngWithPreflightAsync(string path, PngPagePreflight preflight, bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        DocumentOutput.ValidatePngPreflightSnapshot(Snapshot, preflight, this);
        return DocumentOutput.RenderWorksheetPrintPngAsync(this, preflight.Options, null, (Path.GetFullPath(path), overwrite),
            preflight, cancellationToken);
    }

    internal Task<DecodedRaster> RenderPrintPageAsync(int pageNumber, int maximumWidth, int maximumHeight, CancellationToken token)
    {
        var page = PageAt(pageNumber);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumHeight, 1);
        double dpi = Math.Min(600, 72 * Math.Min(maximumWidth / page.Width, maximumHeight / page.Height));
        return DocumentOutput.RenderWorksheetPrintRasterAsync(this, pageNumber, dpi, token);
    }

    private PngPageOptions PngOptions(PngPageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _ = PageAt(options.PageNumber);
        PngPageWriter.ValidateOptions(options);
        return options with
        {
            CalculationTime = Environment.CalculationTime,
            CultureName = Environment.CultureName,
            WorksheetSource = Environment.WorksheetSource
        };
    }

    private WorksheetPrintPage PageAt(int pageNumber) =>
        pageNumber >= 1 && pageNumber <= PageCount ? Pages[pageNumber - 1] :
            throw new ArgumentOutOfRangeException(nameof(pageNumber), "指定的打印页面不存在。");
}
