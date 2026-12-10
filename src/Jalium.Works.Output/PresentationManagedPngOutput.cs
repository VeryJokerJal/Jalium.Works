using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static PreparedPngPage? PrepareManagedPresentationPng(DocumentSnapshot snapshot, PresentationDocument deck, PngPageOptions options,
        CancellationToken token, PresentationPageCache? cache = null, FixedPageFontCollector? fonts = null, CultureInfo? culture = null)
    {
        var visible = deck.Slides.Where(slide => !slide.Hidden).ToArray();
        if (options.PageNumber < 1 || options.PageNumber > visible.Length) return null;
        var slide = visible[options.PageNumber - 1];
        var receipt = PngPageWriter.Prepare(snapshot.Revision, options, deck.Width, deck.Height);
        uint background = options.Background == PngBackground.Transparent ? 0 : GraphicsSlideReader.White;
        if (options.Background == PngBackground.Document && !GraphicsSlideReader.TryColor(slide.Background, background, out background))
            return null;

        var scene = cache?.PeekGraphics(deck, slide) ?? new GraphicsSlideReader(deck).Read(slide, token, includeText: true);
        if (scene is null || !scene.HasText) return null;
        using var renderer = new PageRenderer(snapshot, token, culture: culture) { FontUsage = fonts };
        var prepared = renderer.PrepareManagedSlidePng(receipt, deck, background, scene);
        if (prepared is not null)
        {
            RecordPngSlideMetricEvidence(slide, fonts);
            cache?.UseGraphics(deck, slide, scene, token);
        }
        return prepared;
    }

    private static void RecordPngSlideMetricEvidence(Slide slide, FixedPageFontCollector? fonts)
    {
        // GrowShape measures with a separate renderer and caches the fitted geometry without font evidence.
        if (fonts is not null && slide.DrawingObjects.Any(UsesGrowingSlideTextFrame))
            fonts.Merge([], isComplete: false);
    }

    private sealed partial class PageRenderer
    {
        internal PreparedPngPage? PrepareManagedSlidePng(PngPageReceipt receipt, PresentationDocument deck, uint background,
            GraphicsSlideScene scene)
        {
            var bullets = scene.Items.Select(item => item.Text).OfType<SlideObject>()
                .SelectMany(SlidePictureAssets.EffectiveBullets).Select(bullet => deck.Assets[bullet.AssetId]);
            if (!ManagedWordFonts.TryCreate(token, default, out _managedWordFonts, culture: culture) ||
                GraphicsSlidePng.DecodeImages(scene, token, bullets) is not { } images)
                return null;
            using var raster = new ManagedPageRaster(receipt, deck.Width, deck.Height, background, token);
            try
            {
                foreach (var item in scene.Items)
                {
                    token.ThrowIfCancellationRequested();
                    raster.Save();
                    raster.Transform(item.Transform);
                    if (item.Clip is { } clip) raster.Clip(clip.X, clip.Y, clip.Width, clip.Height);
                    if (item.Raster is { } image && item.ImageBounds is { } destination)
                        raster.Image(images[image.Asset.Id], destination);
                    foreach (var path in item.Paths)
                        raster.Path(path.Segments, path.Transform, path.Fill, path.Stroke, path.EvenOdd);
                    if (item.Text is { } text && !DrawManagedSlidePngText(raster, text, images)) return null;
                    raster.Restore();
                }
                raster.VerifyState();
                return new(receipt, raster.Width, raster.Height, raster.DrawTile);
            }
            catch (Exception error) when (error is ManagedWordFontUnavailableException or ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        private bool DrawManagedSlidePngText(ManagedPageRaster raster, SlideObject item, Dictionary<Guid, DecodedRaster> images)
        {
            if (!ReserveManagedSlideText(item, raster.TryReserveText)) return false;
            var layout = LayoutSlideText(item);
            if (layout.Bounds is { Width: > 0, Height: > 0 })
            {
                foreach (var line in layout.Lines)
                {
                    token.ThrowIfCancellationRequested();
                    var clip = layout.ClipFor(line);
                    float clipLeft = (float)clip.X, clipTop = (float)clip.Y;
                    // Retain the shared layout's float edges when converting the clip to dimensions.
                    float clipWidth = clipLeft + (float)clip.Width - clipLeft;
                    float clipHeight = clipTop + (float)clip.Height - clipTop;
                    var transform = layout.TransformFor(line);
                    if (line.PictureAssetId is { } picture)
                    {
                        raster.Save();
                        raster.Transform(transform);
                        if (raster.Clip(clipLeft, clipTop, clipWidth, clipHeight))
                            raster.Image(images[picture], line.PictureBounds);
                        raster.Restore();
                        continue;
                    }
                    DrawManagedRasterLine(raster, line.Measure.Content with { EndsParagraph = line.EndsParagraph }, (float)line.Left,
                        (float)line.Top, (float)line.AvailableWidth, line.Alignment, clipLeft, clipTop, clipWidth, clipHeight,
                        textTransform: transform);
                }
            }
            if (layout.Overflow)
                foreach (var circle in SlideOverflowPaths(item))
                    raster.Path(circle, SlideOverflowInk, null);
            return true;
        }
    }
}
