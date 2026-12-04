using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal sealed record WordPreviewScene(FixedPageRecording Drawing, double Width, double Height, uint Background);

    internal static int CountWordPreviewPages(DocumentSnapshot snapshot, CultureInfo culture, CancellationToken token)
    {
        var document = (TextDocument)snapshot.Document;
        using var renderer = new PageRenderer(snapshot, token, culture: culture);
        return renderer.CountWordPreviewPages(document);
    }

    internal static (WordPreviewScene Scene, WordTextPageGeometry Text) RecordWordPreviewPage(DocumentSnapshot snapshot,
        int pageNumber, int pageCount, CultureInfo culture, CancellationToken token)
    {
        using var renderer = new PageRenderer(snapshot, token, culture: culture);
        return renderer.RecordWordPreviewPage((TextDocument)snapshot.Document, pageNumber, pageCount);
    }

    internal static DecodedRaster RasterizeWordPreviewPage(WordPreviewScene scene, long revision, int pageNumber,
        double dpi, CancellationToken token) => PageRenderer.RasterizeWordPreviewPage(scene, revision, pageNumber, dpi, token);

    private sealed partial class PageRenderer
    {
        internal static DecodedRaster RasterizeWordPreviewPage(WordPreviewScene scene, long revision, int pageNumber,
            double dpi, CancellationToken token)
        {
            var receipt = PngPageWriter.Prepare(revision, new(pageNumber, dpi), scene.Width, scene.Height);
            using var raster = new ManagedPageRaster(receipt, scene.Width, scene.Height, scene.Background, token);
            scene.Drawing.Replay(new RasterPageCanvas(raster), token);
            raster.VerifyState();
            return new(receipt.PixelWidth, receipt.PixelHeight, PngPageWriter.RenderManagedPixels(receipt, raster.DrawTile, token),
                scene.Background >> 24 != 255);
        }

        internal int CountWordPreviewPages(TextDocument document) => LayoutText(null, document, document.GetSectionLayouts(), 0);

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
