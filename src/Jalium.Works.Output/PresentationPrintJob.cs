using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public enum PresentationPrintScale { Fit, Fill, ActualSize }
public enum PresentationPrintColor { Color, Grayscale, BlackAndWhite }
public enum PresentationPrintLayout { Slides, Notes, Handouts }
public enum PresentationHandoutOrder { Rows, Columns }

/// <summary>The position of a source slide on one printed page, in paper points.</summary>
public sealed record PresentationPrintPlacement(int SlideNumber, LogicalBounds Bounds);

/// <summary>One physical printed page and the source slides it contains.</summary>
/// <param name="Number">One-based printed page number.</param>
/// <param name="Slides">Source slides in reading order.</param>
/// <param name="NotesPart">One-based continuation number for notes pages. Other layouts return null.</param>
public sealed record PresentationPrintPage(int Number, ImmutableArray<PresentationPrintPlacement> Slides, int? NotesPart = null);

internal readonly record struct PresentationPrintSheet(PresentationPrintPage Page, FixedPageRecording? Notes = null);

/// <summary>Paper dimensions in points, after applying the desired orientation.</summary>
public sealed record PresentationPrintPaper(double Width, double Height);

/// <summary>Paper margins in points.</summary>
public sealed record PresentationPrintMargins(double Left = 0, double Top = 0, double Right = 0, double Bottom = 0);

/// <summary>Presentation printing options. Slide ranges use one-based source slide numbers.</summary>
public sealed record PresentationPrintOptions
{
    /// <summary>When omitted, uses the document's paper for the selected layout.</summary>
    public PresentationPrintPaper? Paper { get; init; }
    public PresentationPrintMargins Margins { get; init; } = new();
    /// <summary>The source slide rectangle to retain, in points from the top left.</summary>
    public LogicalBounds? SlideCrop { get; init; }
    public PresentationPrintScale Scale { get; init; }
    public PresentationPrintColor Color { get; init; }
    public int FirstSlide { get; init; } = 1;
    public int? LastSlide { get; init; }
    public bool IncludeHiddenSlides { get; init; }
    public PresentationPrintLayout Layout { get; init; }
    /// <summary>Handouts accept 1, 2, 3, 4, 6, or 9 slides per page.</summary>
    public int SlidesPerHandout { get; init; } = 3;
    public PresentationHandoutOrder HandoutOrder { get; init; }
    public bool UseMaster { get; init; } = true;
    public bool ShowSlideNumbers { get; init; } = true;
    /// <summary>An explicit value overrides the composite layout's master page-number setting.</summary>
    public bool? ShowPageNumbers { get; init; }
}

/// <summary>A fixed revision and one page layout for preview, PDF, and PNG.</summary>
public sealed class PresentationPrintJob
{
    internal const int MaximumPages = 1_000;
    private const double MaximumPaperSize = 14_400;

    internal PresentationPrintJob(DocumentSnapshot snapshot, PresentationPrintOptions options, FixedPageSettings environment)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("演示文稿打印需要演示文稿快照。", nameof(snapshot));
        if (!Enum.IsDefined(options.Scale) || !Enum.IsDefined(options.Color) || !Enum.IsDefined(options.Layout) ||
            !Enum.IsDefined(options.HandoutOrder))
            throw new ArgumentOutOfRangeException(nameof(options), "请选择有效的打印版式、顺序、缩放方式和色彩模式。");
        if (options.Layout == PresentationPrintLayout.Handouts && !PresentationPrintMaster.ValidHandoutCount(options.SlidesPerHandout))
            throw new ArgumentOutOfRangeException(nameof(options), "讲义每页可放置 1、2、3、4、6 或 9 张幻灯片。");

        Snapshot = snapshot;
        Options = options;
        Environment = environment;
        var documentPaper = deck.PrintPaper(options.Layout == PresentationPrintLayout.Handouts);
        Paper = options.Paper ?? (options.Layout == PresentationPrintLayout.Slides
            ? new(deck.Width, deck.Height) : new(documentPaper.Width, documentPaper.Height));
        Master = !options.UseMaster ? null : options.Layout switch
        {
            PresentationPrintLayout.Notes => deck.NotesMaster,
            PresentationPrintLayout.Handouts => deck.HandoutMaster,
            _ => null
        };
        if (!(Paper.Width is >= 1 and <= MaximumPaperSize && Paper.Height is >= 1 and <= MaximumPaperSize))
            throw new ArgumentOutOfRangeException(nameof(options), "纸张宽度和高度必须在 1 到 14,400 pt 之间。");
        var margins = options.Margins;
        if (margins is null || !(margins.Left >= 0 && margins.Top >= 0 && margins.Right >= 0 && margins.Bottom >= 0))
            throw new ArgumentException("纸张边距必须为非负数。", nameof(options));
        PrintableArea = new(margins.Left, margins.Top, Paper.Width - margins.Left - margins.Right,
            Paper.Height - margins.Top - margins.Bottom);
        if (!(PrintableArea.Width >= 1 && PrintableArea.Height >= 1))
            throw new ArgumentException("边距必须为纸张保留至少 1 pt 的可用宽度和高度。", nameof(options));

        SlideRegion = options.SlideCrop ?? new(0, 0, deck.Width, deck.Height);
        if (!(SlideRegion.X >= 0 && SlideRegion.Y >= 0 && SlideRegion.Width >= 1 && SlideRegion.Height >= 1 &&
            SlideRegion.X + SlideRegion.Width <= deck.Width + 0.000001 &&
            SlideRegion.Y + SlideRegion.Height <= deck.Height + 0.000001))
            throw new ArgumentException("裁切区域必须位于幻灯片内，并保留至少 1 pt 的宽度和高度。", nameof(options));

        int last = options.LastSlide ?? deck.Slides.Length;
        if (options.FirstSlide < 1 || last < options.FirstSlide || last > deck.Slides.Length)
            throw new ArgumentOutOfRangeException(nameof(options), "请选择演示文稿内有效的起止幻灯片。");
        var pages = ImmutableArray.CreateBuilder<int>();
        int slidesPerPage = options.Layout == PresentationPrintLayout.Handouts ? options.SlidesPerHandout : 1;
        for (int index = options.FirstSlide - 1; index < last; index++)
        {
            if (!options.IncludeHiddenSlides && deck.Slides[index].Hidden) continue;
            if (pages.Count == MaximumPages * slidesPerPage)
                throw new InvalidDataException("当前一次输出最多支持 1,000 页。");
            pages.Add(index + 1);
        }
        if (pages.Count == 0)
            throw new InvalidOperationException("所选范围没有可打印的幻灯片。");
        SlideNumbers = pages.ToImmutable();

        Composite = options.Layout == PresentationPrintLayout.Slides ? null : new(this, documentPaper);
        Sheets = DocumentOutput.PlanPresentationPrint(this, deck);
        Pages = Sheets.Select(sheet => sheet.Page).ToImmutableArray();
    }

    internal DocumentSnapshot Snapshot { get; }
    internal FixedPageSettings Environment { get; }
    internal PresentationPrintMaster? Master { get; }
    internal bool UsesHandoutFrames => Options.Layout == PresentationPrintLayout.Handouts &&
        Master?.HandoutFrames.Length == Options.SlidesPerHandout;
    internal PresentationPaperLayout? Composite { get; }
    internal ImmutableArray<PresentationPrintSheet> Sheets { get; }
    internal DocumentOutput.PresentationPageCache SlideDrawings { get; } = new();

    public long Revision => Snapshot.Revision;
    public PresentationPrintOptions Options { get; }
    public PresentationPrintPaper Paper { get; }
    public LogicalBounds PrintableArea { get; }
    public LogicalBounds SlideRegion { get; }
    /// <summary>The selected one-based source slide numbers, in presentation order.</summary>
    public ImmutableArray<int> SlideNumbers { get; }
    public ImmutableArray<PresentationPrintPage> Pages { get; }
    public int PageCount => Pages.Length;

    internal Task<DecodedRaster> RenderPrintPageAsync(int pageNumber, int maximumWidth, int maximumHeight, CancellationToken token)
    {
        if (pageNumber < 1 || pageNumber > PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageNumber), "指定的打印页面不存在。");
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumHeight, 1);
        double dpi = Math.Min(600, Math.Min(maximumWidth * 72d / Paper.Width, maximumHeight * 72d / Paper.Height));
        return DocumentOutput.RenderPresentationPrintRasterAsync(this, pageNumber, dpi, token);
    }

    public Task<PdfArtifact> RenderPdfAsync(string title, CancellationToken cancellationToken = default) =>
        DocumentOutput.RenderPresentationPrintPdfAsync(this, title, cancellationToken);

    public async Task<PdfArtifact> ExportPdfAsync(string title, string path, bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        var pdf = await RenderPdfAsync(title, cancellationToken).ConfigureAwait(false);
        await AtomicFile.WriteAsync(path, pdf.Bytes, overwrite, cancellationToken).ConfigureAwait(false);
        return pdf;
    }

    /// <summary>Prepares a page by its print order without writing pixels. PNG clip coordinates are in paper points.</summary>
    public Task<PngPagePreflight> PreflightPagePngAsync(PngPageOptions options, CancellationToken cancellationToken = default) =>
        DocumentOutput.PreflightPresentationPrintPngAsync(this, options, cancellationToken);

    /// <summary>Writes a page by its print order. PNG clip coordinates are in paper points.</summary>
    public Task<PngPageReceipt> RenderPagePngAsync(Stream output, PngPageOptions options,
        CancellationToken cancellationToken = default) =>
        DocumentOutput.RenderPresentationPrintPngAsync(this, output, options, cancellationToken);

    public Task<PngPageReceipt> ExportPagePngAsync(string path, PngPageOptions options, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        AtomicFile.WriteAsync(path, overwrite, (output, token) => RenderPagePngAsync(output, options, token), cancellationToken);

    /// <summary>Exports an approved page from this frozen print layout.</summary>
    public Task<PngPageReceipt> ExportPagePngWithPreflightAsync(string path, PngPagePreflight preflight, bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        DocumentOutput.ValidatePngPreflightSnapshot(Snapshot, preflight, this);
        return AtomicFile.WriteAsync(path, overwrite, (output, token) =>
            DocumentOutput.RenderPresentationPrintPngAsync(this, output, preflight.Options, token, preflight), cancellationToken);
    }
}
