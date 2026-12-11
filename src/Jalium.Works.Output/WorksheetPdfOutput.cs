using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal const string ManagedWorksheetPdfVersion = "works-managed-worksheet-pdf-1";

    private static PdfArtifact? TryRenderManagedWorksheetPdf(DocumentSnapshot snapshot, WorkbookDocument workbook, string title,
        DateTimeOffset? calculationTime, CultureInfo? culture, FixedPageFontCollector? fonts, WorksheetPrintSource? source,
        CancellationToken token, bool archival = false)
    {
        if (workbook.Sheets.IsDefaultOrEmpty)
            return null;
        var observations = fonts is null ? null : new FixedPageFontCollector();
        using var renderer = new PageRenderer(snapshot, token, calculationTime, culture: culture)
        {
            WorksheetSource = source ?? (string.IsNullOrEmpty(title) ? null : new(WorksheetPrintSource.FromPath(title).FileName)),
            FontUsage = observations
        };
        var artifact = renderer.CreateManagedWorksheetPdf(workbook, title, archival);
        if (artifact is not null && observations is not null) fonts!.Merge(observations.Snapshot(), observations.IsComplete);
        return artifact;
    }

    private sealed partial class PageRenderer
    {
        private const int MaximumWorksheetPdfOperations = 400_000;
        private int _worksheetPdfOperations;

        internal PdfArtifact? CreateManagedWorksheetPdf(WorkbookDocument workbook, string title, bool archival = false)
        {
            const int characterLimit = 160_000;
            if (!ManagedWordFonts.TryCreate(token, default, out _managedWordFonts, allowUnnamedLinuxFallback: true, culture: culture))
                return null;
            var document = new NativeTextPdfSink(title, $"Document {workbook.Id:D}, revision {snapshot.Revision}",
                false, characterLimit, trimClippedGlyphs: true);
            var drawing = new ManagedWorksheetPageDrawing(this, token, native: document);
            var target = new WorksheetPageTarget((number, width, height) =>
            {
                document.BeginPage(number, width, height, FixedPageColor.White);
                return drawing;
            }, static () => { });
            try
            {
                RenderWorkbook(target, workbook);
                using var bytes = new MemoryStream();
                return document.TryWrite(bytes, token, archival)
                    ? new PdfArtifact(snapshot.Revision, _pageCount, bytes.ToArray()) { RendererVersion = ManagedWorksheetPdfVersion }
                    : null;
            }
            catch (Exception error) when (error is ManagedWordFontUnavailableException or ArgumentOutOfRangeException) { return null; }
        }

        private sealed record WorksheetPageTarget(Func<int, double, double, WorksheetPageDrawing?> Begin, Action End,
            int? LastPage = null, Action<WorksheetPrintRegion>? Region = null, Action<Worksheet>? Sheet = null);

        private WorksheetPageDrawing? BeginWorksheet(WorksheetPageTarget target, double width, double height) =>
            target.Begin(NextPageNumber(), width, height);

        private sealed class ManagedWorksheetPageDrawing(PageRenderer renderer, CancellationToken token, NativeTextPdfSink? native = null,
            ManagedPageRaster? raster = null) : WorksheetPageDrawing
        {
            private const long MaximumImagePixels = 20_000_000;
            private Dictionary<(Guid Asset, bool Monochrome), NativePdfImage>? _images;
            private Action<InlinePicture, float, float>? _drawPicture;
            private long _imagePixels;

            internal override void ReserveText(string text)
            {
                raster?.ReserveText(text);
                if (native is not null && !native.TryReserveText(text)) throw new ManagedWordFontUnavailableException();
            }

            internal override void Save()
            {
                if (raster is not null) raster.Save();
                else native!.Page.Save();
            }

            internal override void Restore()
            {
                if (raster is not null) raster.Restore();
                else native!.Page.Restore();
            }

            internal override void ClipRect(FixedPageRect bounds)
            {
                if (raster is not null) raster.Clip(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
                else native!.Page.Clip(NativePdfPath.FromSegments(RectanglePath(bounds)));
            }

            internal override void Translate(float x, float y) => Transform(Matrix3x2.CreateTranslation(x, y));
            internal override void Scale(float scale) => Transform(Matrix3x2.CreateScale(scale));
            internal override void Scale(float sx, float sy, float x, float y) => Transform(Matrix3x2.CreateScale(sx, sy, new(x, y)));
            internal override void Rotate(float degrees, float x, float y) =>
                Transform(Matrix3x2.CreateRotation(degrees * (MathF.PI / 180), new(x, y)));

            private void Transform(Matrix3x2 matrix)
            {
                if (raster is not null) raster.Transform(matrix);
                else native!.Page.Transform(matrix);
            }

            internal override void DrawSingle(string value, float left, float top, float width, TextPiece style,
                ParagraphAlignment alignment)
            {
                if (value.Length == 0 || width <= 0) return;
                ReserveText(value);
                var line = renderer.Lines([style with { Text = value }], float.PositiveInfinity, style.Points).First();
                DrawLine(line, left, top, width, alignment, FixedPageRect.Create(left, top, width, line.Height));
            }

            internal override void DrawLine(TextLine line, float left, float top, float width, ParagraphAlignment alignment, FixedPageRect clip)
            {
                if (raster is not null)
                {
                    DrawManagedRasterLine(raster, line, left, top, width, alignment, clip.Left, clip.Top,
                        clip.Width, clip.Height, _drawPicture ??= DrawInlinePicture);
                    return;
                }
                Charge();
                native!.DrawLine(line, left, top, width, alignment, clip.Left, clip.Top, clip.Width, clip.Bottom,
                    _drawPicture ??= DrawInlinePicture);
                if (native.Failed) throw new ManagedWordFontUnavailableException();
            }

            internal override void Fill(FixedPageRect bounds, uint color)
            {
                if (!(bounds.Width > 0 && bounds.Height > 0)) return;
                if (raster is not null) raster.Path(RectanglePath(bounds), color, null);
                else
                {
                    Charge();
                    native!.Page.FillRectangle(new(bounds.Left, bounds.Top, bounds.Width, bounds.Height), FixedPageColor.Pdf(color));
                }
            }

            internal override void HorizontalGradient(FixedPageRect bounds, uint left, uint right)
            {
                if (raster is not null)
                    raster.Image(GradientSamples(left, right), new(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
                else
                {
                    Charge();
                    native!.Page.FillHorizontalGradient(new(bounds.Left, bounds.Top, bounds.Width, bounds.Height), left, right);
                }
            }

            internal override void Stroke(FixedPageRect bounds, uint color, float thickness) => DrawPath(RectanglePath(bounds), color, thickness);

            internal override void Line(Vector2 first, Vector2 last, uint color, float thickness) =>
                DrawPath([new(FixedPathVerb.Move, first), new(FixedPathVerb.Line, last)], color, thickness);

            internal override void RoundRectangle(FixedPageRect bounds, float rx, float ry, uint color, float? thickness) =>
                DrawPath(RoundedRectangle(bounds, rx, ry), color, thickness);

            internal override void Ellipse(Vector2 center, float rx, float ry, uint color, float? thickness) =>
                DrawPath(RoundedRectangle(FixedPageRect.Create(center.X - rx, center.Y - ry, 2 * rx, 2 * ry), rx, ry), color, thickness);

            internal override void Polygon(IList<ChartPoint> points, uint color)
            {
                if (raster is null) Charge(points.Count);
                var segments = new FixedPathSegment[points.Count + 1];
                Vector2 first = new((float)points[0].X, (float)points[0].Y);
                segments[0] = new(FixedPathVerb.Move, first);
                for (int index = 1; index < points.Count; index++)
                    segments[index] = new(FixedPathVerb.Line, new((float)points[index].X, (float)points[index].Y));
                segments[^1] = new(FixedPathVerb.Close, first);
                DrawPath(segments, color);
            }

            internal override void Raster(FixedPageRect bounds, RasterAsset picture, ImageCrop? crop, bool monochrome)
            {
                if (raster is not null)
                {
                    raster.Image(bounds.Left, bounds.Top, bounds.Width, bounds.Height, picture, crop, monochrome);
                    return;
                }
                Charge();
                var image = Image(picture, monochrome);
                if (crop is null)
                {
                    native!.Page.DrawImage(image, new(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
                    return;
                }
                double width = bounds.Width / (1 - crop.Left - crop.Right);
                double height = bounds.Height / (1 - crop.Top - crop.Bottom);
                native!.Page.Save();
                native.Page.Clip(NativePdfPath.FromSegments(RectanglePath(bounds)));
                native.Page.DrawImage(image, new(bounds.Left - crop.Left * width, bounds.Top - crop.Top * height, width, height));
                native.Page.Restore();
            }

            private void DrawInlinePicture(InlinePicture picture, float x, float y)
            {
                var frame = picture.Frame;
                float centerX = x + (float)frame.Width / 2, centerY = y + (float)frame.Height / 2;
                float width = (float)frame.ImageWidth, height = (float)frame.ImageHeight;
                Save();
                if (picture.Model.Rotation % 360 != 0) Rotate((float)(picture.Model.Rotation % 360), centerX, centerY);
                Raster(FixedPageRect.Create(centerX - width / 2, centerY - height / 2, width, height), picture.Asset!,
                    picture.Model.Crop, monochrome: false);
                Restore();
            }

            private NativePdfImage Image(RasterAsset asset, bool monochrome)
            {
                _images ??= [];
                var key = (asset.Id, monochrome);
                if (_images.TryGetValue(key, out var image)) return image;
                long pixels = (long)asset.PixelWidth * asset.PixelHeight;
                if (pixels > MaximumImagePixels - _imagePixels) throw new ManagedWordFontUnavailableException();
                if (!monochrome && RasterAssetDecoder.TryGetJpegColorTransform(asset, out int transform))
                    image = new(asset.PixelWidth, asset.PixelHeight, asset.Bytes.AsSpan(), transform);
                else
                {
                    var decoded = DecodeWorksheetRaster(asset, monochrome, token);
                    image = new(decoded.Width, decoded.Height, decoded.Pixels);
                }
                _imagePixels += pixels;
                _images.Add(key, image);
                return image;
            }

            private void DrawPath(FixedPathSegment[] segments, uint color, float? thickness = null)
            {
                if (raster is not null)
                {
                    raster.Path(segments, color, thickness);
                    return;
                }
                Charge();
                var path = NativePdfPath.FromSegments(segments);
                if (thickness is { } width) native!.Page.Stroke(path, FixedPageColor.Pdf(color), width);
                else native!.Page.Fill(path, FixedPageColor.Pdf(color));
            }

            private void Charge(int count = 1)
            {
                if (count > MaximumWorksheetPdfOperations - renderer._worksheetPdfOperations)
                    throw new ManagedWordFontUnavailableException();
                renderer._worksheetPdfOperations += count;
            }

            private static FixedPathSegment[] RectanglePath(FixedPageRect bounds) =>
            [
                new(FixedPathVerb.Move, new(bounds.Left, bounds.Top)), new(FixedPathVerb.Line, new(bounds.Right, bounds.Top)),
                new(FixedPathVerb.Line, new(bounds.Right, bounds.Bottom)), new(FixedPathVerb.Line, new(bounds.Left, bounds.Bottom)),
                new(FixedPathVerb.Close, new(bounds.Left, bounds.Top))
            ];

            private static FixedPathSegment[] RoundedRectangle(FixedPageRect bounds, float rx, float ry)
            {
                rx = Math.Min(rx, bounds.Width / 2);
                ry = Math.Min(ry, bounds.Height / 2);
                if (rx <= 0 || ry <= 0) return RectanglePath(bounds);
                const float kappa = .55228475f;
                float left = bounds.Left, right = bounds.Right, top = bounds.Top, bottom = bounds.Bottom;
                float dx = rx * (1 - kappa), dy = ry * (1 - kappa);
                return
                [
                    new(FixedPathVerb.Move, new(left + rx, top)), new(FixedPathVerb.Line, new(right - rx, top)),
                    new(FixedPathVerb.Cubic, new(right, top + ry), new(right - dx, top), new(right, top + dy)),
                    new(FixedPathVerb.Line, new(right, bottom - ry)),
                    new(FixedPathVerb.Cubic, new(right - rx, bottom), new(right, bottom - dy), new(right - dx, bottom)),
                    new(FixedPathVerb.Line, new(left + rx, bottom)),
                    new(FixedPathVerb.Cubic, new(left, bottom - ry), new(left + dx, bottom), new(left, bottom - dy)),
                    new(FixedPathVerb.Line, new(left, top + ry)),
                    new(FixedPathVerb.Cubic, new(left + rx, top), new(left, top + dy), new(left + dx, top)),
                    new(FixedPathVerb.Close, new(left + rx, top))
                ];
            }
        }

        private static DecodedRaster DecodeWorksheetRaster(RasterAsset asset, bool monochrome, CancellationToken token,
            PictureColorAdjustments colors = default)
        {
            try { return DecodeFixedPageRaster(asset, monochrome, token, colors); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                throw new ManagedWordFontUnavailableException();
            }
        }

        private static DecodedRaster DecodeFixedPageRaster(RasterAsset asset, bool monochrome, CancellationToken token,
            PictureColorAdjustments colors = default)
        {
            var decoded = RasterAssetDecoder.Decode(asset);
            if (!colors.IsIdentity) new PictureColorTransform(colors).Apply(decoded.Pixels, cancellationToken: token);
            if (!monochrome) return decoded;
            var color = decoded.Pixels;
            for (int index = 0; index < color.Length; index += 4)
            {
                if ((index & 32767) == 0) token.ThrowIfCancellationRequested();
                color[index] = color[index + 1] = color[index + 2] =
                    (byte)Math.Round(.2126 * color[index] + .7152 * color[index + 1] + .0722 * color[index + 2]);
            }
            return decoded;
        }
    }
}
