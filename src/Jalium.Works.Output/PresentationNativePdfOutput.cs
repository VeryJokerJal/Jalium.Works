using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal const string ManagedPresentationPdfVersion = "works-managed-presentation-pdf-1";

    private static PdfArtifact? TryRenderManagedPresentationPdf(DocumentSnapshot snapshot, PresentationDocument deck, string title,
        PresentationPageCache? cache, FixedPageFontCollector? fonts, CancellationToken token, bool archival = false)
    {
        var usage = fonts is null ? null : new FixedPageFontCollector();
        using var renderer = new PageRenderer(snapshot, token) { FontUsage = usage };
        var result = renderer.CreateManagedPresentationPdf(deck, title, cache, archival);
        if (result is not null && usage is not null) fonts!.Merge(usage.Snapshot(), usage.IsComplete);
        return result;
    }

    private sealed partial class PageRenderer
    {
        internal PdfArtifact? CreateManagedPresentationPdf(PresentationDocument deck, string title, PresentationPageCache? cache,
            bool archival = false)
        {
            const int maximumCharacters = 160_000;
            var visible = deck.Slides.Where(slide => !slide.Hidden).ToArray();
            if (visible.Length is 0 or > 1_000 ||
                !visible.Any(slide => slide.DrawingObjects.Any(item => item.Text.Length != 0 || item.RichText is not null)))
                return null;
            if (!ManagedWordFonts.TryCreate(token, default, out _managedWordFonts)) return null;
            var sink = new NativeTextPdfSink(title, $"Document {deck.Id:D}, revision {snapshot.Revision}", false, maximumCharacters);
            var reader = new GraphicsSlideReader(deck);
            var painter = new GraphicsSlidePdf.Painter(token);
            var recorded = cache is null ? null : new List<(Slide Slide, GraphicsSlideScene Scene)>(visible.Length);
            try
            {
                for (int index = 0; index < visible.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var slide = visible[index];
                    if (!GraphicsSlideReader.TryColor(slide.Background, GraphicsSlideReader.White, out uint background))
                        return null;
                    var scene = cache?.PeekGraphics(deck, slide) ?? reader.Read(slide, token,
                        includeText: slide.DrawingObjects.Any(item => item.Text.Length != 0 || item.RichText is not null));
                    if (scene is null) return null;
                    sink.BeginPage(index + 1, deck.Width, deck.Height, background);
                    if (!painter.Draw(sink.Page, scene, item => DrawManagedSlideText(sink, item, deck, painter))) return null;
                    recorded?.Add((slide, scene));
                }
                using var output = new MemoryStream();
                if (!sink.TryWrite(output, token, archival)) return null;
                if (cache is not null && recorded is not null)
                    foreach (var (slide, scene) in recorded) cache.UseGraphics(deck, slide, scene, token);
                return new(snapshot.Revision, visible.Length, output.ToArray()) { RendererVersion = ManagedPresentationPdfVersion };
            }
            catch (Exception error) when (error is ManagedWordFontUnavailableException or ArgumentOutOfRangeException)
            {
                // The compatibility renderer handles shapes or font substitutions outside this profile.
                return null;
            }
        }

        private bool DrawManagedSlideText(NativeTextPdfSink sink, SlideObject item, PresentationDocument deck, GraphicsSlidePdf.Painter painter)
        {
            if (!ReserveManagedSlideText(item, sink.TryReserveText)) return false;

            var layout = LayoutSlideText(item);
            if (layout.Bounds is { Width: > 0, Height: > 0 })
            {
                foreach (var line in layout.Lines)
                {
                    token.ThrowIfCancellationRequested();
                    var bounds = layout.ClipFor(line);
                    float left = (float)bounds.X, top = (float)bounds.Y;
                    float width = (float)bounds.Width, bottom = top + (float)bounds.Height;
                    var transform = layout.TransformFor(line);
                    if (line.PictureAssetId is { } picture)
                    {
                        sink.Page.Save();
                        if (!transform.IsIdentity) sink.Page.Transform(transform);
                        sink.Page.Clip(GraphicsSlidePdf.Rectangle(bounds));
                        bool drawn = painter.RecordImage(sink.Page, deck.Assets[picture], line.PictureBounds);
                        sink.Page.Restore();
                        if (!drawn) return false;
                        continue;
                    }
                    if (!transform.IsIdentity)
                    {
                        sink.Page.Save();
                        sink.Page.Transform(transform);
                    }
                    sink.DrawLine(line.Measure.Content with { EndsParagraph = line.EndsParagraph }, (float)line.Left,
                        (float)line.Top, (float)line.AvailableWidth, line.Alignment, left, top, width, bottom);
                    if (!transform.IsIdentity) sink.Page.Restore();
                    if (sink.Failed) return false;
                }
            }
            if (layout.Overflow)
                foreach (var circle in SlideOverflowPaths(item))
                    sink.Page.Fill(GraphicsSlidePdf.Path(circle), new(166, 85, 29));
            return true;
        }

    }
}
