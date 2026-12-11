using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordPrintLayout
{
    SinglePage,
    TwoPagesPerSide,
    FourPagesPerSide,
    SixPagesPerSide,
    EightPagesPerSide,
    NinePagesPerSide,
    SixteenPagesPerSide,
    Booklet
}

/// <summary>Paper dimensions in points in the desired orientation. Booklets use landscape paper.</summary>
public readonly record struct WordPrintPaper(double Width, double Height);

/// <summary>An inclusive range of one-based physical pages in the source document.</summary>
public readonly record struct WordPrintRange(int FirstPage, int LastPage);

public sealed record WordPrintOptions
{
    public WordPrintLayout Layout { get; init; }
    /// <summary>Uses the source paper unless a size is supplied. Multi-page layouts use the first selected page's paper.</summary>
    public WordPrintPaper? Paper { get; init; }
    /// <summary>One-based pages of the selected review view, before imposition. Empty prints all pages.</summary>
    public ImmutableArray<WordPrintRange> Ranges { get; init; } = [];
    /// <summary>Equal outer margins in points. Defaults to 0 on original paper and 5 mm on a composed sheet.</summary>
    public double? Margin { get; init; }
    /// <summary>The spacing between cells in points. Defaults to 4 mm.</summary>
    public double? Gap { get; init; }
    /// <summary>Shows pending changes and authors inline, including removed and moved-away text.</summary>
    public bool IncludeRevisionMarks { get; init; }
}

/// <summary>A cell on the printed side and the aspect-fitted page within it, measured from the top left in points.</summary>
public sealed record WordPrintSlot(int? SourcePage, LayoutRect Cell, LayoutRect? PlacedPage);

/// <summary>One printable side. For booklets, front and back of a physical sheet are consecutive.</summary>
public sealed record WordPrintSide(int Number, int SheetNumber, bool IsBack, WordPrintPaper Paper, ImmutableArray<WordPrintSlot> Slots);

/// <summary>A frozen Word revision with a paper plan shared by preview, PDF, and PNG output.</summary>
public sealed class WordPrintJob
{
    internal const double PointsPerMillimeter = 72d / 25.4;
    private readonly WordPagePreview _preview;
    private readonly DocumentSnapshot _snapshot;
    private readonly CultureInfo _culture;
    private readonly WordPrintProjection?[] _projections;
    private readonly SemaphoreSlim _renderGate = new(1);
    private CachedSide? _recent;

    internal WordPrintJob(WordPagePreview preview, DocumentSnapshot snapshot, CultureInfo culture, WordPrintOptions options,
        ImmutableArray<LogicalBounds> sourcePaper, bool showsRevisionMarks)
    {
        _preview = preview;
        _snapshot = snapshot;
        _culture = culture;
        Options = options;
        ShowsRevisionMarks = showsRevisionMarks;

        (int columns, int rows) = options.Layout switch
        {
            WordPrintLayout.SinglePage => (1, 1),
            WordPrintLayout.TwoPagesPerSide or WordPrintLayout.Booklet => (2, 1),
            WordPrintLayout.FourPagesPerSide => (2, 2),
            WordPrintLayout.SixPagesPerSide => (3, 2),
            WordPrintLayout.EightPagesPerSide => (4, 2),
            WordPrintLayout.NinePagesPerSide => (3, 3),
            WordPrintLayout.SixteenPagesPerSide => (4, 4),
            _ => throw new ArgumentOutOfRangeException(nameof(options), "请选择有效的打印版式。")
        };
        if (options.Paper is { } specified &&
            !(specified.Width is >= 1 and <= 14_400 && specified.Height is >= 1 and <= 14_400))
            throw new ArgumentOutOfRangeException(nameof(options), "纸张宽度和高度必须在 1 到 14,400 pt 之间。");
        bool booklet = options.Layout == WordPrintLayout.Booklet;
        bool originalPaper = options.Layout == WordPrintLayout.SinglePage && options.Paper is null;
        double margin = options.Margin ?? (originalPaper ? 0 : 5 * PointsPerMillimeter);
        double gap = options.Gap ?? 4 * PointsPerMillimeter;
        if (!double.IsFinite(margin) || margin < 0 || !double.IsFinite(gap) || gap < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "纸边和页间距必须为非负数。");

        SourcePages = SelectPages(sourcePaper.Length, options.Ranges, showsRevisionMarks);
        _projections = new WordPrintProjection?[sourcePaper.Length + 1];
        IsOriginalLayout = !showsRevisionMarks && originalPaper && margin == 0 && SourcePages.Length == sourcePaper.Length;

        var firstPaper = PaperOf(SourcePages[0]);
        var sheetPaper = options.Paper ?? firstPaper;
        if ((booklet || options.Paper is null && columns > rows) && sheetPaper.Width < sheetPaper.Height)
            sheetPaper = new(sheetPaper.Height, sheetPaper.Width);
        if (!booklet && sheetPaper.Width < sheetPaper.Height)
            (columns, rows) = (rows, columns);

        int slotsPerSide = columns * rows;
        int sides = booklet ? ((SourcePages.Length + 3) / 4) * 2 : (SourcePages.Length + slotsPerSide - 1) / slotsPerSide;
        var result = ImmutableArray.CreateBuilder<WordPrintSide>(sides);
        for (int index = 0; index < sides; index++)
        {
            var paper = originalPaper ? PaperOf(SourcePages[index]) : sheetPaper;
            double cellWidth = (paper.Width - 2 * margin - (columns - 1) * gap) / columns;
            double cellHeight = (paper.Height - 2 * margin - (rows - 1) * gap) / rows;
            if (cellWidth < 1 || cellHeight < 1)
                throw new ArgumentException("请缩小纸边或页间距，为每页至少保留 1 pt 的宽度和高度。", nameof(options));

            var slots = ImmutableArray.CreateBuilder<WordPrintSlot>(slotsPerSide);
            for (int slot = 0; slot < slotsPerSide; slot++)
            {
                var cell = new LayoutRect(margin + slot % columns * (cellWidth + gap),
                    margin + slot / columns * (cellHeight + gap), cellWidth, cellHeight);
                int sourceIndex = booklet ? BookletPageIndex(index, slot, sides * 2) : index * slotsPerSide + slot;
                if (sourceIndex >= SourcePages.Length)
                {
                    slots.Add(new(null, cell, null));
                    continue;
                }
                int page = SourcePages[sourceIndex];
                var source = PaperOf(page);
                double scale = Math.Min(cellWidth / source.Width, cellHeight / source.Height);
                double width = source.Width * scale, height = source.Height * scale;
                var placed = new LayoutRect(cell.X + (cell.Width - width) / 2, cell.Y + (cell.Height - height) / 2, width, height);
                slots.Add(new(page, cell, placed));
                _projections[page] = new(index + 1,
                    FixedPageRect.Create((float)cell.X, (float)cell.Y, (float)cell.Width, (float)cell.Height),
                    (float)placed.X, (float)placed.Y, (float)scale);
            }
            result.Add(new(index + 1, booklet ? index / 2 + 1 : index + 1, booklet && index % 2 != 0, paper, slots.MoveToImmutable()));
        }
        Sides = result.MoveToImmutable();

        WordPrintPaper PaperOf(int page)
        {
            var bounds = sourcePaper[page - 1];
            return new(bounds.Width, bounds.Height);
        }
    }

    public long Revision => _preview.Revision;
    public WordPrintOptions Options { get; }
    /// <summary>Whether the job displays pending changes from its frozen revision.</summary>
    public bool ShowsRevisionMarks { get; }
    /// <summary>Page count of the selected review view, before the range or print layout is applied.</summary>
    public int SourcePageCount => _projections.Length - 1;
    public ImmutableArray<int> SourcePages { get; }
    public ImmutableArray<WordPrintSide> Sides { get; }
    public int SideCount => Sides.Length;
    internal bool IsOriginalLayout { get; }
    internal WordPagePreview Preview => _preview;
    internal int? SideForSourcePage(int page) => page > 0 && page < _projections.Length ? _projections[page]?.Side : null;

    /// <summary>Renders each printable side in order with searchable text and remapped links.</summary>
    public Task<PdfArtifact> RenderPdfAsync(string title, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        return IsOriginalLayout ? _preview.RenderPdfAsync(title, cancellationToken) : Task.Run(() =>
            DocumentOutput.RenderWordPrintPdf(_snapshot, _culture, title, _projections,
                Sides.Select(side => new LogicalBounds(0, 0, side.Paper.Width, side.Paper.Height)).ToImmutableArray(),
                ShowsRevisionMarks, cancellationToken), cancellationToken);
    }

    public async Task<PdfArtifact> ExportPdfAsync(string title, string path, bool overwrite = false, CancellationToken cancellationToken = default)
    {
        var pdf = await RenderPdfAsync(title, cancellationToken).ConfigureAwait(false);
        await AtomicFile.WriteAsync(path, pdf.Bytes, overwrite, cancellationToken).ConfigureAwait(false);
        return pdf;
    }

    /// <summary>Prepares a printable side as PNG without writing pixels. Clip coordinates are on the paper, in points.</summary>
    public Task<PngPagePreflight> PreflightPagePngAsync(PngPageOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var effective = _preview.EffectivePngOptions(options);
        return UsePngSideAsync(effective, (scene, token) =>
            DocumentOutput.PreflightWordPreviewPngAsync(_snapshot, scene, effective, PngRendererVersion, this, token),
            cancellationToken);
    }

    /// <summary>Writes a one-based printable side as PNG. Clip coordinates are on the paper, in points.</summary>
    public Task<PngPageReceipt> RenderPagePngAsync(Stream output, PngPageOptions options, CancellationToken cancellationToken = default) =>
        RenderPagePngAsync(output, options, null, cancellationToken);

    private Task<PngPageReceipt> RenderPagePngAsync(Stream output, PngPageOptions options, PngPagePreflight? preflight,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        if (!output.CanWrite) throw new ArgumentException("输出流需要可写。", nameof(output));
        return UsePngSideAsync(options, (scene, token) =>
            DocumentOutput.WriteWordPreviewPngAsync(output, scene, Revision, options, PngRendererVersion, preflight, token),
            cancellationToken);
    }

    private string PngRendererVersion => IsOriginalLayout ? DocumentOutput.WordPreviewPngRenderer : DocumentOutput.WordPrintPngRenderer;

    private Task<T> UsePngSideAsync<T>(PngPageOptions options, Func<DocumentOutput.WordPreviewScene, CancellationToken, Task<T>> render,
        CancellationToken token)
    {
        if (IsOriginalLayout) return _preview.UsePagePngSceneAsync(options, render, token);
        PngPageWriter.ValidateOptions(options);
        return UseSideAsync(options.PageNumber, options.Background, render, token);
    }

    public Task<PngPageReceipt> ExportPagePngAsync(string path, PngPageOptions options, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        AtomicFile.WriteAsync(path, overwrite, (output, token) => RenderPagePngAsync(output, options, token), cancellationToken);

    /// <summary>Exports an approved page from this frozen print layout.</summary>
    public Task<PngPageReceipt> ExportPagePngWithPreflightAsync(string path, PngPagePreflight preflight, bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        DocumentOutput.ValidatePngPreflightSnapshot(_snapshot, preflight, this);
        return AtomicFile.WriteAsync(path, overwrite,
            (output, token) => RenderPagePngAsync(output, preflight.Options, preflight, token), cancellationToken);
    }

    internal Task<DecodedRaster> RenderPrintPageAsync(int side, int maximumWidth, int maximumHeight, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumHeight, 1);
        return IsOriginalLayout ? _preview.RenderPrintPageAsync(side, maximumWidth, maximumHeight, token) :
            RenderSideAsync(side, paper => WordPagePreview.PrintDpi(paper.Width, paper.Height, maximumWidth, maximumHeight), token);
    }

    internal Task<DecodedRaster> RenderPreviewAsync(int side, double displayWidth, CancellationToken token) =>
        RenderSideAsync(side, paper => WordPagePreview.PreviewDpi(paper.Width, paper.Height, displayWidth), token);

    private Task<DecodedRaster> RenderSideAsync(int side, Func<WordPrintPaper, double> dpi, CancellationToken token) =>
        UseSideAsync(side, PngBackground.Document, (scene, cancellation) => Task.FromResult(
            DocumentOutput.RasterizeWordPreviewPage(scene, Revision, side, dpi(new(scene.Width, scene.Height)), cancellation)), token);

    private async Task<T> UseSideAsync<T>(int side, PngBackground background,
        Func<DocumentOutput.WordPreviewScene, CancellationToken, Task<T>> render, CancellationToken token)
    {
        if (side < 1 || side > SideCount)
            throw new ArgumentOutOfRangeException(nameof(side), "指定的打印纸面不存在。");
        await _renderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                if (_recent is not { } latest || latest.Side != side || latest.Background != background)
                {
                    var physical = Sides[side - 1];
                    var scene = DocumentOutput.RecordWordPrintSide(_snapshot, _culture, _projections, side,
                        physical.Paper.Width, physical.Paper.Height, background, ShowsRevisionMarks, token);
                    latest = new(side, background, scene);
                    _recent = scene.Drawing.EstimatedBytes + scene.Drawing.ImageBytes <= 64L * 1024 * 1024 ? latest : null;
                }
                return render(latest.Scene, token);
            }, token).ConfigureAwait(false);
        }
        finally { _renderGate.Release(); }
    }

    private static int BookletPageIndex(int side, int slot, int paddedPages)
    {
        // Fold landscape sheets with the binding on the left. Each back follows its front.
        int sheet = side / 2;
        return (side % 2, slot) switch
        {
            (0, 0) => paddedPages - 1 - 2 * sheet,
            (0, _) => 2 * sheet,
            (1, 0) => 2 * sheet + 1,
            _ => paddedPages - 2 - 2 * sheet
        };
    }

    private static ImmutableArray<int> SelectPages(int count, ImmutableArray<WordPrintRange> ranges, bool marked)
    {
        if (ranges.IsDefaultOrEmpty) return [.. Enumerable.Range(1, count)];
        var selected = new bool[count + 1];
        foreach (var range in ranges)
        {
            if (range.FirstPage < 1 || range.LastPage < range.FirstPage || range.LastPage > count)
                throw new ArgumentOutOfRangeException(nameof(ranges), marked
                    ? $"标记版页范围必须在 1 至 {count} 之间。" : $"原文页范围必须在 1 至 {count} 之间。");
            Array.Fill(selected, true, range.FirstPage, range.LastPage - range.FirstPage + 1);
        }
        return [.. Enumerable.Range(1, count).Where(page => selected[page])];
    }

    private sealed record CachedSide(int Side, PngBackground Background, DocumentOutput.WordPreviewScene Scene);
}

public static partial class WordSdk
{
    /// <summary>Freezes a Word revision, applies the requested paper layout, and prepares print output.</summary>
    public static async Task<WordPrintJob> OpenPrintJobAsync(WorksSession session, WordPrintOptions? options = null,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        var preview = await OpenPagePreviewAsync(session, revision, cancellationToken).ConfigureAwait(false);
        return await preview.CreatePrintJobAsync(options, cancellationToken).ConfigureAwait(false);
    }
}
