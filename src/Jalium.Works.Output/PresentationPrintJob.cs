using System.Collections.Immutable;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public enum PresentationPrintScale { Fit, Fill, ActualSize }
public enum PresentationPrintColor { Color, Grayscale, BlackAndWhite }

/// <summary>Paper dimensions in points, after applying the desired orientation.</summary>
public sealed record PresentationPrintPaper(double Width, double Height);

/// <summary>Paper margins in points.</summary>
public sealed record PresentationPrintMargins(double Left = 0, double Top = 0, double Right = 0, double Bottom = 0);

/// <summary>A full-slide print layout. Slide ranges use one-based source slide numbers.</summary>
public sealed record PresentationPrintOptions
{
    /// <summary>Uses the slide dimensions when omitted.</summary>
    public PresentationPrintPaper? Paper { get; init; }
    public PresentationPrintMargins Margins { get; init; } = new();
    /// <summary>The source slide rectangle to retain, in points from the top left.</summary>
    public LogicalBounds? SlideCrop { get; init; }
    public PresentationPrintScale Scale { get; init; }
    public PresentationPrintColor Color { get; init; }
    public int FirstSlide { get; init; } = 1;
    public int? LastSlide { get; init; }
    public bool IncludeHiddenSlides { get; init; }
}

/// <summary>A fixed revision and one page layout for preview, PDF, and PNG.</summary>
public sealed class PresentationPrintJob
{
    private const int MaximumPages = 1_000;
    private const double MaximumPaperSize = 14_400;

    internal PresentationPrintJob(DocumentSnapshot snapshot, PresentationPrintOptions options, FixedPageSettings environment)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("演示文稿打印需要演示文稿快照。", nameof(snapshot));
        if (!Enum.IsDefined(options.Scale) || !Enum.IsDefined(options.Color))
            throw new ArgumentOutOfRangeException(nameof(options), "请选择有效的缩放方式和色彩模式。");

        Snapshot = snapshot;
        Options = options;
        Environment = environment;
        Paper = options.Paper ?? new(deck.Width, deck.Height);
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
        for (int index = options.FirstSlide - 1; index < last; index++)
        {
            if (!options.IncludeHiddenSlides && deck.Slides[index].Hidden) continue;
            if (pages.Count == MaximumPages) throw new InvalidDataException("当前一次输出最多支持 1,000 页。");
            pages.Add(index + 1);
        }
        if (pages.Count == 0)
            throw new InvalidOperationException("所选范围没有可打印的幻灯片。");
        SlideNumbers = pages.ToImmutable();

        double horizontal = PrintableArea.Width / SlideRegion.Width;
        double vertical = PrintableArea.Height / SlideRegion.Height;
        double scale = options.Scale switch
        {
            PresentationPrintScale.Fill => Math.Max(horizontal, vertical),
            PresentationPrintScale.ActualSize => 1,
            _ => Math.Min(horizontal, vertical)
        };
        double left = PrintableArea.X + (PrintableArea.Width - SlideRegion.Width * scale) / 2 - SlideRegion.X * scale;
        double top = PrintableArea.Y + (PrintableArea.Height - SlideRegion.Height * scale) / 2 - SlideRegion.Y * scale;
        Projection = Matrix3x2.CreateScale((float)scale) * Matrix3x2.CreateTranslation((float)left, (float)top);
    }

    internal DocumentSnapshot Snapshot { get; }
    internal FixedPageSettings Environment { get; }
    internal Matrix3x2 Projection { get; }
    internal DocumentOutput.PresentationPageCache Pages { get; } = new();

    public long Revision => Snapshot.Revision;
    public PresentationPrintOptions Options { get; }
    public PresentationPrintPaper Paper { get; }
    public LogicalBounds PrintableArea { get; }
    public LogicalBounds SlideRegion { get; }
    /// <summary>The one-based source slide number for each page in print order.</summary>
    public ImmutableArray<int> SlideNumbers { get; }
    public int PageCount => SlideNumbers.Length;

    public Task<PdfArtifact> RenderPdfAsync(string title, CancellationToken cancellationToken = default) =>
        DocumentOutput.RenderPresentationPrintPdfAsync(this, title, cancellationToken);

    public async Task<PdfArtifact> ExportPdfAsync(string title, string path, bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        var pdf = await RenderPdfAsync(title, cancellationToken).ConfigureAwait(false);
        await AtomicFile.WriteAsync(path, pdf.Bytes, overwrite, cancellationToken).ConfigureAwait(false);
        return pdf;
    }

    /// <summary>Writes a page by its print order. PNG clip coordinates are in paper points.</summary>
    public Task<PngPageReceipt> RenderPagePngAsync(Stream output, PngPageOptions options,
        CancellationToken cancellationToken = default) =>
        DocumentOutput.RenderPresentationPrintPngAsync(this, output, options, cancellationToken);

    public Task<PngPageReceipt> ExportPagePngAsync(string path, PngPageOptions options, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        AtomicFile.WriteAsync(path, overwrite, (output, token) => RenderPagePngAsync(output, options, token), cancellationToken);
}
