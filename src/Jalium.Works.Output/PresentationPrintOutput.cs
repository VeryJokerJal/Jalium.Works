using System.Numerics;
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

    private const string PresentationPrintPngRenderer = "works-png-presentation-print-1";

    internal static async Task<PngPagePreflight> PreflightPresentationPrintPngAsync(PresentationPrintJob job,
        PngPageOptions options, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        var effective = options with
        {
            CalculationTime = job.Environment.CalculationTime,
            CultureName = job.Environment.CultureName,
            WorksheetSource = null
        };
        var (image, width, height) = await RenderPresentationPrintPngCoreAsync(job, null, effective, null, token).ConfigureAwait(false);
        return CreatePngPreflight(job.Snapshot, effective, image, width, height, PresentationPrintPngRenderer, job);
    }

    internal static async Task<PngPageReceipt> RenderPresentationPrintPngAsync(PresentationPrintJob job, Stream output,
        PngPageOptions options, CancellationToken token, PngPagePreflight? preflight = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException("输出流需要可写。", nameof(output));
        return (await RenderPresentationPrintPngCoreAsync(job, output, options, preflight, token).ConfigureAwait(false)).Receipt;
    }

    private static Task<(PngPageReceipt Receipt, double Width, double Height)> RenderPresentationPrintPngCoreAsync(
        PresentationPrintJob job, Stream? output, PngPageOptions options, PngPagePreflight? preflight, CancellationToken token) =>
        Task.Run(async () =>
        {
            ArgumentNullException.ThrowIfNull(options);
            PngPageWriter.ValidateOptions(options);
            if (options.PageNumber > job.PageCount)
                throw new ArgumentOutOfRangeException(nameof(options), "指定的打印页面不存在。");
            using var renderer = CreatePrintRenderer(job, token);
            return await renderer.WritePngPageWithGeometryAsync(output, options, null, preflight is null ? null :
                (image, width, height) => ValidatePngPreflightRender(preflight, image, width, height, PresentationPrintPngRenderer))
                .ConfigureAwait(false);
        }, token);

    internal static Task<DecodedRaster> RenderPresentationPrintRasterAsync(PresentationPrintJob job, int pageNumber,
        double dpi, CancellationToken token) => Task.Run(() =>
    {
        using var renderer = CreatePrintRenderer(job, token);
        return renderer.RasterizePrintPage(pageNumber, dpi);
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

        internal DecodedRaster RasterizePrintPage(int pageNumber, double dpi)
        {
            var page = RecordPngPage(new(pageNumber, dpi));
            var colors = PrintColors();
            using var raster = ReplayPageRaster(page, token, colors);
            byte[] pixels = PngPageWriter.RenderManagedPixels(page.Receipt, raster.DrawTile, token, colors?.IsBinary == true);
            return new(page.Receipt.PixelWidth, page.Receipt.PixelHeight, pixels, HasAlpha: false);
        }

        private PresentationPrintColorConversion? PrintColors() =>
            PresentationPrint is { Options.Color: not PresentationPrintColor.Color } print ? new(print.Options.Color, token) : null;

        private void RenderPrintDeck(PageTarget target, PresentationDocument deck, PresentationPrintJob job, PngBackground background)
        {
            var printable = PrintRect(job.PrintableArea);
            var source = PrintRect(job.SlideRegion);
            var composition = job.Composite;
            var master = job.Master;
            var artwork = master is { Artwork.IsEmpty: false } ? new Slide(Guid.Empty, null, master.Artwork) : null;
            foreach (var sheet in job.Sheets)
            {
                var canvas = Begin(target, job.Paper.Width, job.Paper.Height, FixedPageColor.White);
                if (canvas is null) continue;
                canvas.Save();
                canvas.ClipRect(printable);
                if (composition is not null && master is not null)
                {
                    if (background == PngBackground.Document && master.Background is { } paperColor)
                        Fill(canvas, printable, Color(paperColor, FixedPageColor.White));
                    if (artwork is not null)
                    {
                        canvas.Save();
                        canvas.Transform(composition.MasterTransform);
                        RenderSlide(canvas, deck, artwork);
                        canvas.Restore();
                    }
                }

                foreach (var placement in sheet.Page.Slides)
                {
                    var projection = PlacePrintedSlide(job, placement.Bounds);
                    var slide = deck.Slides[placement.SlideNumber - 1];
                    canvas.Save();
                    canvas.ClipRect(PrintRect(placement.Bounds));
                    canvas.Transform(projection.Transform);
                    canvas.ClipRect(source);
                    if (background == PngBackground.Document && slide.Background is { } fill)
                        Fill(canvas, source, Color(fill, FixedPageColor.White));
                    var drawing = job.SlideDrawings.Acquire(deck, slide, () => RecordSlide(deck, slide));
                    drawing.Drawing.Replay(canvas, token);
                    canvas.Restore();
                    if (composition is not null)
                        DrawPrintedSlideCaption(canvas, job, sheet.Page, placement, projection.Visible, composition);
                }

                sheet.Notes?.Replay(canvas, token);
                if (composition is not null) DrawPaperFields(canvas, job, sheet.Page.Number, composition);
                canvas.Restore();
                target.End();
                if (target.LastPage == _pageCount) return;
            }
        }

        private static (Matrix3x2 Transform, LogicalBounds Visible) PlacePrintedSlide(PresentationPrintJob job, LogicalBounds slot)
        {
            var source = job.SlideRegion;
            double horizontal = slot.Width / source.Width;
            double vertical = slot.Height / source.Height;
            double scale = job.Options.Scale switch
            {
                PresentationPrintScale.Fill => Math.Max(horizontal, vertical),
                PresentationPrintScale.ActualSize => 1,
                _ => Math.Min(horizontal, vertical)
            };
            double left = slot.X + (slot.Width - source.Width * scale) / 2;
            double top = slot.Y + (slot.Height - source.Height * scale) / 2;
            var translation = Matrix3x2.CreateTranslation((float)(left - source.X * scale), (float)(top - source.Y * scale));
            return (Matrix3x2.CreateScale((float)scale) * translation,
                PresentationPaperLayout.Intersect(new(left, top, source.Width * scale, source.Height * scale), slot));
        }

        private void DrawPrintedSlideCaption(FixedPageCanvas canvas, PresentationPrintJob job, PresentationPrintPage page,
            PresentationPrintPlacement placement, LogicalBounds visible, PresentationPaperLayout layout)
        {
            var outline = new FixedPagePaint(Color("#9DAAB0", FixedPageColor.White), .55f);
            canvas.DrawRect(PrintRect(visible), outline);
            if (job.Options.Layout == PresentationPrintLayout.Handouts && job.Options.SlidesPerHandout == 3 && !job.UsesHandoutFrames)
            {
                float start = (float)(layout.Body.X + layout.Body.Width - placement.Bounds.Width);
                float end = (float)(layout.Body.X + layout.Body.Width);
                float bottom = (float)(visible.Y + visible.Height);
                for (float y = (float)visible.Y + 12; y <= bottom; y += 12)
                    canvas.DrawLine(start, y, end, y, outline);
            }

            if (!job.Options.ShowSlideNumbers) return;
            string number = placement.SlideNumber.ToString(culture);
            var style = new PresentationMasterText { PointSize = 9, Color = "#4D5B63" };
            if (page.NotesPart is { } part)
            {
                string label = part > 1 ? $"幻灯片 {number}　·　续页 {part.ToString(culture)}" : $"幻灯片 {number}";
                DrawPaperText(canvas, label, style with { Bold = true }, placement.Bounds with
                {
                    Y = placement.Bounds.Y - 15, Height = 14
                });
                return;
            }
            DrawPaperText(canvas, number, style with { Alignment = ParagraphAlignment.Right },
                new(visible.X, visible.Y + visible.Height + 1, visible.Width, 13));
        }

        private void DrawPaperFields(FixedPageCanvas canvas, PresentationPrintJob job, int page, PresentationPaperLayout layout)
        {
            foreach (var field in layout.Fields)
            {
                string text = field.Kind switch
                {
                    PresentationPaperField.Number => page.ToString(culture),
                    PresentationPaperField.Date when field.Text.AutomaticDate => job.Environment.CalculationTime.ToString("d", culture),
                    _ => field.Text.Text
                };
                DrawPaperText(canvas, text, field.Text, field.Bounds);
            }
        }

        private void DrawPaperText(FixedPageCanvas canvas, string text, PresentationMasterText style, LogicalBounds bounds)
        {
            var clip = PrintRect(bounds);
            canvas.Save();
            canvas.ClipRect(clip);
            float y = clip.Top;
            foreach (var line in Lines(PaperText(text.ReplaceLineEndings("\n"), style), clip.Width, (float)style.PointSize))
            {
                if (y >= clip.Bottom) break;
                DrawLine(canvas, line, clip.Left, y, clip.Width, style.Alignment);
                y += line.Height;
            }
            canvas.Restore();
        }

        private static FixedPageRect PrintRect(LogicalBounds bounds) =>
            FixedPageRect.Create((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height);
    }
}
