using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal static class GraphicsSlidePdf
{
    internal const string RendererVersion = "works-graphics-pdf-1";

    internal static PdfArtifact? TryRender(DocumentSnapshot snapshot, PresentationDocument deck, string title,
        DocumentOutput.PresentationPageCache? cache, CancellationToken token, bool archival = false)
    {
        var visible = deck.Slides.Where(slide => !slide.Hidden).ToArray();
        if (visible.Length is 0 or > 1_000) return null;

        var writer = new NativePdfWriter(title, $"Document {deck.Id:D}, revision {snapshot.Revision}");
        var reader = new GraphicsSlideReader(deck);
        var recorded = new List<(Slide Slide, GraphicsSlideScene Scene)>(visible.Length);
        var painter = new Painter(token);
        try
        {
            foreach (var slide in visible)
            {
                token.ThrowIfCancellationRequested();
                if (!GraphicsSlideReader.TryColor(slide.Background, GraphicsSlideReader.White, out uint background)) return null;
                var scene = cache?.PeekGraphics(deck, slide) ?? reader.Read(slide, token);
                if (scene is null || scene.HasText) return null;
                recorded.Add((slide, scene));
                var page = writer.AddPage(deck.Width, deck.Height);
                page.FillRectangle(new(0, 0, deck.Width, deck.Height), Argb(background));
                if (!painter.Draw(page, scene)) return null;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Model coordinates may exceed the native writer's PDF number budget.
            return null;
        }

        using var output = new MemoryStream();
        if (!writer.TryWrite(output, int.MaxValue, token, archival)) return null;
        if (cache is not null)
            foreach (var (slide, scene) in recorded) cache.UseGraphics(deck, slide, scene, token);
        return new(snapshot.Revision, visible.Length, output.ToArray())
        {
            RendererVersion = RendererVersion,
            GraphicsPageSize = (PdfSize(deck.Width), PdfSize(deck.Height))
        };

    }

    internal sealed class Painter(CancellationToken token)
    {
        private const long ImagePixelLimit = 20_000_000;
        private readonly Dictionary<Guid, NativePdfImage> _images = [];
        private int _remainingSegments = 320_000;
        private long _pixels;

        internal bool Draw(NativePdfPage page, GraphicsSlideScene scene, Func<SlideObject, bool>? drawText = null)
        {
            _remainingSegments -= scene.SegmentCount + 8 * scene.Items.Length;
            if (_remainingSegments < 0) return false;
            foreach (var item in scene.Items)
            {
                token.ThrowIfCancellationRequested();
                page.Save();
                if (!item.Transform.IsIdentity) page.Transform(item.Transform);
                if (item.Clip is { } clip)
                    page.Clip(item.PictureMask == SlidePictureMask.Ellipse
                        ? Path(GraphicsSlideReader.Ellipse((float)clip.X, (float)clip.Y, (float)(clip.X + clip.Width), (float)(clip.Y + clip.Height)))
                        : Rectangle(clip));
                if (item.PictureOutline is { } outline) page.Clip(Path(outline));
                if (item.Raster is { } raster &&
                    !RecordImage(page, raster.Asset, item.ImageBounds!, item.Opacity, raster.JpegColorTransform)) return false;
                DrawPaths(page, item.Paths, item.Clip is { } frame ? new(frame.X, frame.Y, frame.Width, frame.Height) : null, item.Opacity);
                if (item.Text is { } text && (drawText is null || !drawText(text))) return false;
                page.Restore();
            }
            return true;
        }

        internal bool RecordImage(NativePdfPage page, RasterAsset asset, LogicalBounds destination, byte opacity = 255,
            int? jpegColorTransform = null)
        {
            if (!_images.TryGetValue(asset.Id, out var image))
            {
                _pixels += (long)asset.PixelWidth * asset.PixelHeight;
                if (_pixels > ImagePixelLimit) return false;
                if (jpegColorTransform is { } transform)
                    image = new(asset.PixelWidth, asset.PixelHeight, asset.Bytes.AsSpan(), transform);
                else
                {
                    DecodedRaster decoded;
                    try { decoded = RasterAssetDecoder.Decode(asset); }
                    catch (Exception error) when (error is InvalidDataException or NotSupportedException) { return false; }
                    image = new(decoded.Width, decoded.Height, decoded.Pixels);
                }
                _images.Add(asset.Id, image);
            }
            page.DrawImage(image, new(destination.X, destination.Y, destination.Width, destination.Height), opacity);
            return true;
        }
    }

    internal static void DrawPaths(NativePdfPage page, GraphicsSlidePath[] paths, NativePdfRect? frame, byte opacity)
    {
        if (opacity == 0) return;
        int start = page.CommandOffset;
        foreach (var shape in paths)
        {
            if (shape.Segments.Length == 0) continue;
            var path = Path(shape.Segments);
            page.Save();
            if (!shape.Transform.IsIdentity) page.Transform(shape.Transform);
            if (shape.Fill is { } fill && fill >> 24 != 0) page.Fill(path, Argb(fill), shape.EvenOdd);
            if (shape.Stroke is { } stroke && stroke.Argb >> 24 != 0)
                page.Stroke(path, Argb(stroke.Argb), stroke.Width, (int)stroke.Cap, (int)stroke.Join, stroke.Miter);
            page.Restore();
        }
        if (opacity < 255 && frame is { } bounds) page.FinishOpacityGroup(start, bounds, opacity);
    }

    internal static NativePdfPath Rectangle(LogicalBounds rect) => new NativePdfPath().MoveTo(rect.X, rect.Y)
        .LineTo(rect.X + rect.Width, rect.Y).LineTo(rect.X + rect.Width, rect.Y + rect.Height)
        .LineTo(rect.X, rect.Y + rect.Height).Close();

    internal static NativePdfPath Path(FixedPathSegment[] points)
    {
        var path = new NativePdfPath();
        foreach (var point in points)
        {
            switch (point.Verb)
            {
                case FixedPathVerb.Move: path.MoveTo(point.End.X, point.End.Y); break;
                case FixedPathVerb.Line: path.LineTo(point.End.X, point.End.Y); break;
                case FixedPathVerb.Cubic:
                    path.CurveTo(point.Control1.X, point.Control1.Y, point.Control2.X, point.Control2.Y, point.End.X, point.End.Y);
                    break;
                case FixedPathVerb.Close: path.Close(); break;
            }
        }
        return path;
    }

    private static NativePdfColor Argb(uint color) => new((byte)(color >> 16), (byte)(color >> 8), (byte)color, (byte)(color >> 24));

    private static double PdfSize(double points) => double.Parse(NativePdfSyntax.Number(points), CultureInfo.InvariantCulture);

}
