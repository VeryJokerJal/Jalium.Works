using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static PreparedPngPage? PrepareManagedWordPng(DocumentSnapshot snapshot, TextDocument document,
        PngPageOptions options, CultureInfo? culture, CancellationToken token, FixedPageFontCollector? fonts = null)
    {
        using var renderer = new PageRenderer(snapshot, token, options.CalculationTime, culture: culture) { FontUsage = fonts };
        return renderer.PrepareManagedWordPng(document, options);
    }

    private sealed partial class PageRenderer
    {
        internal PreparedPngPage? PrepareManagedWordPng(TextDocument document, PngPageOptions options)
        {
            if (!TryGetNativeWordLayout(document, out var sections, out int remainingCharacters, managed: true))
                return null;
            if (!ManagedWordFonts.TryCreate(token, default, out _managedWordFonts, culture: culture)) return null;
            try
            {
                using var output = new ManagedWordPngSink(snapshot.Revision, options, remainingCharacters, token);
                LayoutText(null, document, sections, CountPagesForRunningText(document, sections), nativeOutput: output);
                if (output.Failed) return null;
                if (output.Receipt is not { } receipt)
                    throw new ArgumentOutOfRangeException(nameof(options), "指定的页面不存在。");
                return new(receipt, output.Width, output.Height, output.DrawTile);
            }
            catch (ManagedWordFontUnavailableException) { return null; }
        }

        private sealed class ManagedWordPngSink(long revision, PngPageOptions options, int remainingBandCharacters,
            CancellationToken token) : IWordPageOutput, IDisposable
        {
            private const int MaximumPaths = 8_192, MaximumOutlineSegments = 160_000;
            private static readonly SlideSvgStroke TableBorder =
                new(WordTableBorder, WordTableBorderWidth, SlideSvgLineCap.Butt, SlideSvgLineJoin.Miter, 4);
            private static readonly FixedPathSegment[] Rectangle =
            [
                new(FixedPathVerb.Move, new(0, 0)), new(FixedPathVerb.Line, new(1, 0)),
                new(FixedPathVerb.Line, new(1, 1)), new(FixedPathVerb.Line, new(0, 1)), new(FixedPathVerb.Close, new(0, 0))
            ];
            private readonly Dictionary<(ManagedOpenTypeFace, ushort), FixedPathSegment[]> _outlines = [];
            private readonly Dictionary<(Guid Asset, PictureColorAdjustments Colors), DecodedRaster> _images = [];
            private readonly List<RasterLine> _lines = [];
            private WindowsHintedGlyphs? _hinted;
            private LinuxHintedGlyphs? _linuxHinted;
            private int _paths, _outlineSegments;
            private long _work, _imagePixels;
            private double _pageWidth, _pageHeight;
            private uint _background;
            private Matrix3x2 _device;
            private RasterClip _paper;

            internal PngPageReceipt? Receipt { get; private set; }
            internal double Width => _pageWidth;
            internal double Height => _pageHeight;
            public int? LastPage => options.PageNumber;
            public bool Failed { get; private set; }

            public bool TryReserveText(string text)
            {
                if (Failed || Receipt is null) return false;
                if (text.Length > remainingBandCharacters)
                {
                    Failed = true;
                    return false;
                }
                remainingBandCharacters -= text.Length;
                return true;
            }

            public void BeginPage(int number, double width, double height, uint background)
            {
                if (number != options.PageNumber) return;
                Receipt = PngPageWriter.Prepare(revision, options, width, height);
                _background = options.Background switch
                {
                    PngBackground.White => FixedPageColor.White,
                    PngBackground.Transparent => 0,
                    _ => background >> 24 == 0 ? 0 : background
                };
                _pageWidth = width;
                _pageHeight = height;
                _device = PngPageWriter.PageToDevice(Receipt);
                _paper = RasterClip.Rectangle(0, 0, width, height, _device);
            }

            public void DrawTableCell(WordTableCellPaint paint)
            {
                var cell = paint.Bounds;
                if (Failed || Receipt is null || cell.Width <= 0 || cell.Height <= 0) return;
                bool closed = paint.TopEdge && paint.BottomEdge;
                float start = paint.TopEdge ? cell.Top : AlignEdge(cell.Top);
                float end = paint.BottomEdge ? cell.Bottom : AlignEdge(cell.Bottom);
                var path = WordTableCellPath(cell.Left, start, cell.Width, end - start);
                uint color = paint.Fill >> 24 == 0 ? 0 : paint.Fill;
                var paper = new LogicalBounds(0, 0, _pageWidth, _pageHeight);
                if (paint.Borders is { } borders)
                {
                    var marks = new List<RasterMark>();
                    if (!RecordPath(path, Matrix3x2.Identity, color, _paper, marks))
                    {
                        Failed = true;
                        return;
                    }
                    foreach (var mark in borders)
                    {
                        var clip = mark.Clip is { } area ? ClipPath(area, _paper, _device) : _paper;
                        long workOfBorder = PngPageWriter.EstimateManagedPathTileWork(mark.Path, _device, null, mark.Stroke, clip);
                        if (workOfBorder == 0) continue;
                        if (!ReserveWork(workOfBorder))
                        {
                            Failed = true;
                            return;
                        }
                        marks.Add(new(mark.Path, Matrix3x2.Identity, 0, null, Stroke: mark.Stroke, PathClip: mark.Clip));
                    }
                    if (marks.Count != 0) _lines.Add(new(paper, marks));
                    return;
                }

                var border = closed ? path : WordTableBorderPath(cell.Left, start, cell.Width, end - start, paint.TopEdge, paint.BottomEdge);
                long work = closed ? PngPageWriter.EstimateManagedPathTileWork(path, _device, color, TableBorder, _paper) :
                    PngPageWriter.EstimateManagedPathTileWork(path, _device, color, null, _paper) +
                    PngPageWriter.EstimateManagedPathTileWork(border, _device, null, TableBorder, _paper);
                if (work == 0) return;
                if (!ReserveWork(work))
                {
                    Failed = true;
                    return;
                }
                _lines.Add(new(paper, closed ? [new(path, Matrix3x2.Identity, color, null, Stroke: TableBorder)] :
                    [new(path, Matrix3x2.Identity, color, null), new(border, Matrix3x2.Identity, 0, null, Stroke: TableBorder)]));

                // Align adjoining fills to the same device row so fractional antialiasing cannot expose the paper between them.
                float AlignEdge(float edge) => (MathF.Round(edge * _device.M22 + _device.M32) - _device.M32) / _device.M22;
            }

            public void DrawFloatingPictures(FloatingWordPage floating)
            {
                if (Failed || Receipt is null) return;
                var bounds = new LogicalBounds(0, 0, _pageWidth, _pageHeight);
                Record(behind: true);
                if (!Failed) Record(behind: false);

                void Record(bool behind)
                {
                    var marks = new List<RasterMark>();
                    foreach (var item in floating.InPaintOrder(behind))
                    {
                        if (item.Picture is not { } picture) continue;
                        token.ThrowIfCancellationRequested();
                        if (RecordPicture(picture, item.Bounds.Left, item.Bounds.Top, _paper, marks)) continue;
                        Failed = true;
                        return;
                    }
                    if (marks.Count != 0) _lines.Insert(behind ? 0 : _lines.Count, new(bounds, marks));
                }
            }

            public void DrawLine(TextLine line, float x, float y, float width, ParagraphAlignment alignment,
                float clipLeft, float clipTop, float clipWidth, float clipBottom)
            {
                if (Failed || Receipt is null || clipBottom <= clipTop || clipWidth <= 0) return;
                var bounds = new LogicalBounds(clipLeft, clipTop, clipWidth, clipBottom - clipTop);
                var clip = _paper.Intersect(RasterClip.Rectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height, _device));
                if (clip.IsEmpty) return;
                (float left, float baseline, float expansion) = LineOrigin(line, x, y, width, alignment);
                var complex = line.Complex;
                var offsets = complex?.Offsets(expansion);
                var marks = new List<RasterMark>();
                foreach (var mark in WordHighlights(line, left, baseline, expansion))
                    if (!RecordRectangle(mark.Bounds, mark.Color, clip, marks))
                    {
                        Failed = true;
                        return;
                    }
                foreach (var mark in WordEmphasis(line, left, baseline, expansion))
                    if (!RecordPath(mark.Path, Matrix3x2.Identity, mark.Color, clip, marks))
                    {
                        Failed = true;
                        return;
                    }
                foreach (var (glyph, at, readingBaseline) in WordReadings(line, left, baseline, expansion))
                    if (!RecordSpan(glyph, at, readingBaseline, clip, marks, null))
                    {
                        Failed = true;
                        return;
                    }
                for (int index = 0; index < line.Spans.Count; index++)
                {
                    var span = line.Spans[index];
                    float spanLeft = offsets is null ? left : left + offsets[index];
                    var shaped = complex?.Clusters[index].Glyphs;
                    bool recorded;
                    if (span.Text == "\t")
                        recorded = WordTabMarks(span, spanLeft, baseline).All(mark => RecordRectangle(mark, span.Color, clip, marks));
                    else
                        recorded = span.Picture is { } picture
                            ? RecordPicture(picture, spanLeft, baseline - (float)picture.Frame.Height, clip, marks)
                            : span.Text.Length == 0 || RecordSpan(span, spanLeft + span.ReadingInset, baseline + span.BaselineShift, clip, marks, shaped);
                    if (!recorded)
                    {
                        Failed = true;
                        return;
                    }
                    if (offsets is null) left += span.Advance(expansion);
                }
                if (marks.Count != 0) _lines.Add(new(bounds, marks));
            }

            public void DrawTabBar(float x, float top, float bottom)
            {
                if (Failed || Receipt is null || bottom <= top) return;
                var rectangle = FixedPageRect.Create(x - .3f, top, .6f, bottom - top);
                var marks = new List<RasterMark>();
                if (!RecordRectangle(rectangle, 0xff4d5f55, _paper, marks)) Failed = true;
                else if (marks.Count > 0) _lines.Add(new(new(0, 0, _pageWidth, _pageHeight), marks));
            }

            private bool RecordRectangle(FixedPageRect rect, uint color, RasterClip clip, List<RasterMark> marks) =>
                RecordPath(Rectangle, Matrix3x2.CreateScale(rect.Width, rect.Height) *
                    Matrix3x2.CreateTranslation(rect.Left, rect.Top), color, clip, marks);

            private bool RecordPicture(InlinePicture picture, float x, float y, RasterClip clip, List<RasterMark> marks)
            {
                byte opacity = picture.Model.Alpha;
                if (opacity == 0) return true;
                var frame = picture.Frame;
                float width = (float)frame.ImageWidth, height = (float)frame.ImageHeight;
                if (!(width > 0 && height > 0)) return false;
                float centerX = x + (float)frame.Width / 2, centerY = y + (float)frame.Height / 2;
                float left = centerX - width / 2, top = centerY - height / 2;
                var rotation = Matrix3x2.CreateRotation((float)(picture.Model.Rotation % 360 * Math.PI / 180), new(centerX, centerY));
                var rotatedPageToDevice = rotation * _device;
                var imageClip = clip.Intersect(RasterClip.Rectangle(left, top, width, height, rotatedPageToDevice));
                if (imageClip.IsEmpty) return true;
                var colors = picture.Model.ColorAdjustments.GetValueOrDefault();
                if (picture.Model.Svg is { } svg &&
                    PicturePaths(svg.Drawing, new(left, top, width, height), picture.Model.Crop, colors) is { } paths)
                {
                    if (!ReserveWork(PngPageWriter.EstimatePathsTileWork(paths, rotatedPageToDevice, imageClip, opacity, token))) return false;
                    marks.Add(new(null, rotatedPageToDevice, 0, null, imageClip, VectorPaths: paths, Opacity: opacity));
                    return true;
                }
                if (picture.Asset is not { } asset)
                {
                    var bounds = FixedPageRect.Create(left, top, width, height);
                    return Placeholder(bounds, WordPicturePlaceholderEdge) &&
                        Placeholder(WordPicturePlaceholderInterior(bounds), WordPicturePlaceholderFill);

                    bool Placeholder(FixedPageRect rect, uint color) =>
                        RecordPath(Rectangle, Matrix3x2.CreateScale(rect.Width, rect.Height) *
                            Matrix3x2.CreateTranslation(rect.Left, rect.Top) * rotation, color, imageClip, marks);
                }
                if (!ReserveWork(PngPageWriter.EstimateManagedImageTileWork(imageClip))) return false;

                var key = (asset.Id, colors);
                if (!_images.TryGetValue(key, out var image))
                {
                    token.ThrowIfCancellationRequested();
                    long pixels = (long)asset.PixelWidth * asset.PixelHeight;
                    if (pixels > RasterAsset.MaximumPixelCount - _imagePixels || !(asset.Format == RasterFormat.Png
                            ? RasterAssetDecoder.CanDecodePngAsSrgb(asset)
                            : RasterAssetDecoder.TryGetJpegColorTransform(asset, out _))) return false;
                    image = DecodeWorksheetRaster(asset, monochrome: false, token, colors);
                    _imagePixels += pixels;
                    _images.Add(key, image);
                }

                var crop = picture.Model.Crop;
                float sourceLeft = crop is null ? 0 : (float)(crop.Left * image.Width);
                float sourceTop = crop is null ? 0 : (float)(crop.Top * image.Height);
                float sourceRight = crop is null ? image.Width : (float)((1 - crop.Right) * image.Width);
                float sourceBottom = crop is null ? image.Height : (float)((1 - crop.Bottom) * image.Height);
                if (!(sourceRight > sourceLeft && sourceBottom > sourceTop)) return false;
                var transform = Matrix3x2.CreateTranslation(-sourceLeft, -sourceTop) *
                    Matrix3x2.CreateScale(width / (sourceRight - sourceLeft), height / (sourceBottom - sourceTop)) *
                    Matrix3x2.CreateTranslation(left, top) * rotatedPageToDevice;
                marks.Add(new(null, transform, 0, image, imageClip, Opacity: opacity));
                return true;
            }

            private bool RecordSpan(GlyphPiece span, float left, float baseline, RasterClip clip, List<RasterMark> paths,
                PositionedGlyph[]? shaped)
            {
                if (span.Font?.Managed is not { } font) return false;
                uint color = span.Color;
                if ((color >> 24) == 0) return true;
                if (shaped is not null)
                {
                    // Keep fractional OpenType offsets when drawing marks and joined glyphs.
                    foreach (var glyph in shaped)
                        if (!RecordOutline(font, glyph.Id, left + glyph.Position.X, baseline + glyph.Position.Y, color, clip, paths))
                            return false;
                }
                else if (!RecordNominalGlyphs(span.Text, font, left, baseline, color, clip, paths)) return false;
                if (!span.Underline || span.Width <= 0) return true;
                // The existing text underline has device-pixel thickness and sits 1.5 points below the baseline.
                float thickness = (float)(72 / options.Dpi);
                var underline = Matrix3x2.CreateScale(span.Width, thickness) *
                    Matrix3x2.CreateTranslation(left, baseline + 1.5f - thickness * .5f);
                return RecordPath(Rectangle, underline, color, clip, paths);
            }

            private bool RecordNominalGlyphs(string text, ManagedOpenTypeFont font, float left, float baseline,
                uint color, RasterClip clip, List<RasterMark> paths)
            {
                if (!font.TryPlace(text, out var run)) return false;
                float effectiveEm = font.Points * _device.M11;
                if (OperatingSystem.IsLinux())
                {
                    bool hint = LinuxTrueTypeHinting.SupportsSize(effectiveEm);
                    foreach (var glyph in run.Glyphs)
                    {
                        bool drawn = hint && (_linuxHinted ??= new()).TryGetMask(font, glyph.Id, effectiveEm, color, out var mask)
                            ? RecordMask(mask, left + glyph.X, baseline, color, paths)
                            : RecordOutline(font, glyph.Id, left + glyph.X, baseline, color, clip, paths);
                        if (!drawn) return false;
                    }
                }
                else if (font.Face.CanReadOutlines && effectiveEm < HintedGlyphMask.OutlineThreshold)
                {
                    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) ||
                        _hinted is null && !WindowsHintedGlyphs.TryCreate(out _hinted)) return false;
                    foreach (var glyph in run.Glyphs)
                    {
                        if (!_hinted.TryGetMask(font.Face, glyph.Id, effectiveEm, color, out var mask) ||
                            !RecordMask(mask, left + glyph.X, baseline, color, paths)) return false;
                    }
                }
                else
                {
                    foreach (var glyph in run.Glyphs)
                        if (!RecordOutline(font, glyph.Id, left + glyph.X, baseline, color, clip, paths)) return false;
                }
                return true;
            }

            private bool RecordOutline(ManagedOpenTypeFont font, ushort glyph, float left, float baseline,
                uint color, RasterClip clip, List<RasterMark> paths)
            {
                if (!TryGetPath(font.Face, glyph, out var path)) return false;
                var transform = font.PlaceOutline(glyph, left, baseline);
                return RecordPath(path, transform, color, clip, paths);
            }

            private bool RecordMask(HintedGlyphMask mask, float left, float baseline, uint color, List<RasterMark> paths)
            {
                if (mask.Image is not { } image) return true;
                if (!ReserveWork((long)image.Width * image.Height)) return false;
                var placement = mask.Place(Vector2.Transform(new(left, baseline), _device));
                paths.Add(new(null, placement, color, image));
                return true;
            }

            private bool RecordPath(FixedPathSegment[] path, Matrix3x2 transform, uint color, RasterClip clip, List<RasterMark> paths)
            {
                if (path.Length == 0) return true;
                // Measure the whole page so that pixel-aligned crops choose the same renderer.
                long work = PngPageWriter.EstimateManagedFillTileWork(path, transform * _device, color, clip);
                if (work == 0) return true;
                if (!ReserveWork(work)) return false;
                paths.Add(new(path, transform, color, null));
                return true;
            }

            private bool ReserveWork(long work)
            {
                if (++_paths > MaximumPaths || work > FixedRasterSurface.MaximumWork - _work) return false;
                _work += work;
                return true;
            }

            private bool TryGetPath(ManagedOpenTypeFace face, ushort glyph, out FixedPathSegment[] path)
            {
                if (_outlines.TryGetValue((face, glyph), out var cached))
                {
                    path = cached;
                    return true;
                }
                if (HasWordColorGlyphs(face))
                {
                    path = [];
                    return false;
                }
                if (!WordGlyphPath.TryCreate(face, glyph, MaximumOutlineSegments - _outlineSegments, out path)) return false;
                _outlineSegments += path.Length;
                _outlines.Add((face, glyph), path);
                return true;
            }

            internal void DrawTile(FixedRasterSurface surface, Matrix3x2 pageToDevice, CancellationToken token)
            {
                surface.Clear(_background);
                var paper = RasterClip.Rectangle(0, 0, _pageWidth, _pageHeight, pageToDevice);
                foreach (var (bounds, marks) in _lines)
                {
                    token.ThrowIfCancellationRequested();
                    var clip = paper.Intersect(RasterClip.Rectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height, pageToDevice));
                    foreach (var mark in marks)
                    {
                        if (mark.Image is { } image)
                            surface.DrawImage(image, mark.Transform, mark.ImageClip ?? clip, mark.Opacity);
                        else if (mark.VectorPaths is { } paths)
                            surface.DrawPaths(paths, mark.Transform, mark.ImageClip ?? clip, mark.Opacity);
                        else surface.DrawPath(mark.Path!, mark.Transform * pageToDevice, mark.Color, mark.Stroke, false,
                            mark.PathClip is { } region ? ClipPath(region, clip, pageToDevice) : clip);
                    }
                }
            }

            private static RasterClip ClipPath(FixedPageRect rect, RasterClip clip, Matrix3x2 transform) =>
                clip.Intersect(RasterClip.Rectangle(rect.Left, rect.Top, rect.Width, rect.Height, transform));

            public void Dispose()
            {
                if (OperatingSystem.IsWindows()) _hinted?.Dispose();
                _hinted = null;
            }

            private readonly record struct RasterLine(LogicalBounds Bounds, List<RasterMark> Marks);
            private readonly record struct RasterMark(FixedPathSegment[]? Path, Matrix3x2 Transform, uint Color, DecodedRaster? Image,
                RasterClip? ImageClip = null, SlideSvgStroke? Stroke = null, FixedPageRect? PathClip = null,
                GraphicsSlidePath[]? VectorPaths = null, byte Opacity = 255);
        }
    }
}

internal static class WordGlyphPath
{
    internal static bool TryCreate(ManagedOpenTypeFace face, ushort glyph, int availableSegments, out FixedPathSegment[] path)
    {
        path = [];
        if (face.CanReadCffOutlines)
        {
            if (!face.TryReadCffGlyph(glyph, out var outline) || outline.Path.Length > availableSegments) return false;
            // CFF matrices yield em coordinates. The raster placement expects the face's design units.
            float scale = face.UnitsPerEm;
            path = Array.ConvertAll(outline.Path, segment => new FixedPathSegment(segment.Verb,
                segment.End * scale, segment.Control1 * scale, segment.Control2 * scale));
            return true;
        }
        if (!face.TryReadOutline(glyph, out var quadratic) ||
            quadratic.Contours.Sum(contour => contour.Length + 2) > availableSegments) return false;
        path = Create(quadratic);
        return true;
    }

    internal static FixedPathSegment[] Create(OpenTypeOutline outline)
    {
        var path = new List<FixedPathSegment>();
        foreach (var points in outline.Contours)
        {
            var first = points[0];
            var last = points[^1];
            var start = first.OnCurve ? Point(first) : last.OnCurve ? Point(last) : (Point(last) + Point(first)) * .5f;
            int end = !first.OnCurve && last.OnCurve ? points.Length - 1 : points.Length;
            var from = start;
            path.Add(new(FixedPathVerb.Move, start));
            for (int index = first.OnCurve ? 1 : 0; index < end; index++)
            {
                var point = points[index];
                var target = Point(point);
                if (point.OnCurve)
                    path.Add(new(FixedPathVerb.Line, target));
                else
                {
                    var next = index + 1 < end ? points[index + 1] : new(start.X, start.Y, true);
                    var to = next.OnCurve ? Point(next) : (target + Point(next)) * .5f;
                    path.Add(new(FixedPathVerb.Cubic, to, from + (target - from) * (2f / 3f), to + (target - to) * (2f / 3f)));
                    if (next.OnCurve) index++;
                    target = to;
                }
                from = target;
            }
            path.Add(new(FixedPathVerb.Close, start));
        }
        return path.ToArray();

        static Vector2 Point(OpenTypePoint point) => new(point.X, point.Y);
    }
}
