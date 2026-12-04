using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    /// <summary>Captures a presentation revision and resolves its paper layout before generating any output.</summary>
    public static PresentationPrintJob PreparePresentationPrint(DocumentSnapshot snapshot, PresentationPrintOptions? options = null,
        FixedPageSettings? environment = null) =>
        new(snapshot, options ?? new(), environment ?? FixedPageSettings.Capture());

    internal static Task<PdfArtifact> RenderPresentationPrintPdfAsync(PresentationPrintJob job, string title, CancellationToken token) =>
        Task.Run(() =>
        {
            using var renderer = CreatePrintRenderer(job, token);
            return renderer.CreatePdf(title, archival: false);
        }, token);

    internal static Task<PngPageReceipt> RenderPresentationPrintPngAsync(PresentationPrintJob job, Stream output,
        PngPageOptions options, CancellationToken token) => Task.Run(async () =>
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        if (!output.CanWrite) throw new ArgumentException("输出流需要可写。", nameof(output));
        PngPageWriter.ValidateOptions(options);
        if (options.PageNumber > job.PageCount)
            throw new ArgumentOutOfRangeException(nameof(options), "指定的打印页面不存在。");
        using var renderer = CreatePrintRenderer(job, token);
        return await renderer.WritePngPageAsync(output, options).ConfigureAwait(false);
    }, token);

    private static PageRenderer CreatePrintRenderer(PresentationPrintJob job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var renderer = new PageRenderer(job.Snapshot, token, culture: job.Environment.GetCulture())
        {
            PresentationPrint = job,
            FontAssets = job.Environment.FontAssets
        };
        renderer.RegisterFontAssets();
        return renderer;
    }

    private sealed partial class PageRenderer
    {
        internal PresentationPrintJob? PresentationPrint { private get; init; }

        private PresentationPrintColorConversion? PrintColors() =>
            PresentationPrint is { Options.Color: not PresentationPrintColor.Color } print ? new(print.Options.Color, token) : null;

        private void RenderPrintDeck(PageTarget target, PresentationDocument deck, PresentationPrintJob job, PngBackground background)
        {
            var printable = Rect(job.PrintableArea);
            var source = Rect(job.SlideRegion);
            foreach (int number in job.SlideNumbers)
            {
                var canvas = Begin(target, job.Paper.Width, job.Paper.Height, FixedPageColor.White);
                if (canvas is null) continue;
                var slide = deck.Slides[number - 1];
                canvas.Save();
                canvas.ClipRect(printable);
                canvas.Transform(job.Projection);
                canvas.ClipRect(source);
                if (background == PngBackground.Document && slide.Background is { } fill)
                    Fill(canvas, source, Color(fill, FixedPageColor.White));
                var recording = job.Pages.Acquire(deck, slide, () => RecordSlide(deck, slide));
                recording.Drawing.Replay(canvas, token);
                canvas.Restore();
                target.End();
                if (target.LastPage == _pageCount) return;
            }

            static FixedPageRect Rect(LogicalBounds bounds) =>
                FixedPageRect.Create((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height);
        }
    }
}
