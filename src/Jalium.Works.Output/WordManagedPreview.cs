using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal sealed record WordPreviewScene(FixedPageRecording Drawing, double Width, double Height, uint Background);

    internal static ImmutableArray<LogicalBounds> GetWordPreviewPageBounds(DocumentSnapshot snapshot, CultureInfo culture,
        CancellationToken token, bool showRevisionMarks = false) =>
        MeasureWordPreviewPages(snapshot, culture, token, null, showRevisionMarks).Bounds;

    internal static (ImmutableArray<LogicalBounds> Bounds, int? FocusPage) MeasureWordPreviewPages(DocumentSnapshot snapshot,
        CultureInfo culture, CancellationToken token, WordLayoutAnchor? focus, bool showRevisionMarks = false, bool showHiddenText = false)
    {
        using var renderer = new PageRenderer(snapshot, token, culture: culture)
        { MarkWordRevisions = showRevisionMarks, ShowHiddenWordText = showHiddenText };
        var locator = focus is { } target ? new WordAnchorLocator([target]) : null;
        var bounds = renderer.GetWordPreviewPageBounds((TextDocument)snapshot.Document, locator);
        int? page = focus is { } key && locator!.Complete().TryGetValue(key, out var found) ? found.Page : null;
        return (bounds, page);
    }

    internal static PdfArtifact RenderWordPreviewPdf(DocumentSnapshot snapshot, CultureInfo culture,
        int pageCount, string title, CancellationToken token, bool showHiddenText = false)
    {
        using var renderer = new PageRenderer(snapshot, token, culture: culture) { ShowHiddenWordText = showHiddenText };
        return renderer.CreateFixedPagePdf(title, archival: false, wordPageCount: pageCount);
    }

    internal static (WordPreviewScene Scene, WordTextPageGeometry Text) RecordWordPreviewPage(DocumentSnapshot snapshot,
        int pageNumber, int pageCount, CultureInfo culture, CancellationToken token, bool showHiddenText = false)
    {
        using var renderer = new PageRenderer(snapshot, token, culture: culture) { ShowHiddenWordText = showHiddenText };
        return renderer.RecordWordPreviewPage((TextDocument)snapshot.Document, pageNumber, pageCount);
    }

    internal static DecodedRaster RasterizeWordPreviewPage(WordPreviewScene scene, long revision, int pageNumber,
        double dpi, CancellationToken token) => PageRenderer.RasterizeWordPreviewPage(scene, revision, pageNumber, dpi, token);

    internal static Task<PngPageReceipt> WriteWordPreviewPngAsync(Stream output, WordPreviewScene scene, long revision,
        PngPageOptions options, CancellationToken token) => PageRenderer.WriteWordPreviewPngAsync(output, scene, revision, options, token);

    private sealed partial class PageRenderer
    {
        internal static DecodedRaster RasterizeWordPreviewPage(WordPreviewScene scene, long revision, int pageNumber,
            double dpi, CancellationToken token)
        {
            var page = PreparePreviewPng(scene, revision, new(pageNumber, dpi));
            using var raster = ReplayPageRaster(page, token);
            return new(page.Receipt.PixelWidth, page.Receipt.PixelHeight,
                PngPageWriter.RenderManagedPixels(page.Receipt, raster.DrawTile, token), page.Background >> 24 != 255);
        }

        internal static async Task<PngPageReceipt> WriteWordPreviewPngAsync(Stream output, WordPreviewScene scene, long revision,
            PngPageOptions options, CancellationToken token)
        {
            var page = PreparePreviewPng(scene, revision, options);
            using var raster = ReplayPageRaster(page, token);
            await PngPageWriter.WriteManagedAsync(output, page.Receipt, raster.DrawTile, token).ConfigureAwait(false);
            return page.Receipt;
        }

        private static RecordedPngPage PreparePreviewPng(WordPreviewScene scene, long revision, PngPageOptions options) =>
            new(scene.Drawing, PngPageWriter.Prepare(revision, options, scene.Width, scene.Height),
                PageBackground(options, scene.Background), scene.Width, scene.Height);

        internal ImmutableArray<LogicalBounds> GetWordPreviewPageBounds(TextDocument document, WordAnchorLocator? locator)
        {
            var sizes = ImmutableArray.CreateBuilder<LogicalBounds>();
            var target = new PageTarget((_, width, height, _) =>
            {
                sizes.Add(new(0, 0, width, height));
                return null;
            }, static () => { });
            var sections = document.GetSectionLayouts();
            LayoutText(new FixedWordDrawing(this, target), document, sections, CountPagesForRunningText(document, sections), anchors: locator);
            return sizes.ToImmutable();
        }

        internal (WordPreviewScene Scene, WordTextPageGeometry Text) RecordWordPreviewPage(TextDocument document,
            int pageNumber, int pageCount)
        {
            WordPreviewScene? scene = null;
            var collector = new WordTextPageLocator(pageNumber);
            var target = new PageTarget((number, width, height, background) =>
            {
                if (number != pageNumber) return null;
                scene = new(new(token), width, height, background);
                return scene.Drawing;
            }, static () => { }, pageNumber);
            LayoutText(new FixedWordDrawing(this, target), document, document.GetSectionLayouts(), pageCount, textPage: collector);
            if (scene is null) throw new ArgumentOutOfRangeException(nameof(pageNumber), "页面在当前版式中不存在。");
            scene.Drawing.VerifyState();
            return (scene, collector.Complete());
        }
    }
}
