using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed class ManagedPageRaster : IDisposable
        {
            private const int MaximumCharacters = 160_000, MaximumOperations = 24_000, MaximumOutlineSegments = 160_000;
            private const long MaximumImagePixels = 20_000_000;
            private readonly List<RasterOperation> _operations = [];
            private readonly Dictionary<(ManagedOpenTypeFace Face, ushort Glyph), FixedPathSegment[]> _outlines = [];
            private readonly Dictionary<(Guid Asset, bool Monochrome), DecodedRaster> _images = [];
            private readonly Stack<(Matrix3x2 Transform, RasterClip Clip)> _states = new();
            private readonly uint _background;
            private readonly CancellationToken _token;
            private readonly PreviewGlyphCache.Frame? _glyphCache;
            private Matrix3x2 _transform;
            private RasterClip _clip;
            private WindowsHintedGlyphs? _hinted;
            private LinuxHintedGlyphs? _linuxHinted;
            private long _work, _imagePixels;
            private int _characters, _outlineSegments;

            internal ManagedPageRaster(PngPageReceipt receipt, double width, double height, uint background,
                CancellationToken token, PreviewGlyphCache.Frame? glyphCache = null)
            {
                Receipt = receipt;
                Width = width;
                Height = height;
                _background = background;
                _token = token;
                _glyphCache = glyphCache;
                _transform = PngPageWriter.PageToDevice(receipt);
                _clip = RasterClip.Rectangle(0, 0, width, height, _transform);
            }

            internal PngPageReceipt Receipt { get; }
            internal double Width { get; }
            internal double Height { get; }

            internal void ReserveText(string text)
            {
                if (!TryReserveText(text)) throw new ManagedWordFontUnavailableException();
            }

            internal bool TryReserveText(string text)
            {
                if (text.Length > MaximumCharacters - _characters) return false;
                _characters += text.Length;
                return true;
            }

            internal void Save() => _states.Push((_transform, _clip));
            internal void Restore() => (_transform, _clip) = _states.Pop();
            internal void VerifyState()
            {
                if (_states.Count != 0) throw new InvalidOperationException("固定页面绘图状态未恢复。");
            }

            internal void Transform(Matrix3x2 transform) => _transform = transform * _transform;
            internal float DeviceScale => new Vector2(_transform.M11, _transform.M12).Length();
            internal bool Clip(double x, double y, double width, double height)
            {
                _clip = _clip.Intersect(RasterClip.Rectangle(x, y, width, height, _transform));
                return !_clip.IsEmpty;
            }

            internal void ClipEllipse(FixedPageRect bounds) =>
                _clip = _clip.Intersect(RasterClip.Ellipse(bounds.Left, bounds.Top, bounds.Width, bounds.Height, _transform));

            internal void ClipOutline(FixedPathSegment[] outline) =>
                _clip = _clip.Intersect(RasterClip.Outline(outline, _transform));

            internal void DrawSpan(string text, ManagedOpenTypeFont? font, float left, float baseline, uint color,
                float underlineWidth, PositionedGlyph[]? shaped)
            {
                if (color >> 24 == 0) return;
                if (font is null) throw new ManagedWordFontUnavailableException();
                float deviceScale = DeviceScale;
                if (shaped is null)
                    RecordNominalSpan(font, text, left, baseline, color, deviceScale);
                else
                    foreach (var glyph in shaped)
                        RecordOutline(font, glyph.Id, left + glyph.Position.X, baseline + glyph.Position.Y, color);
                if (underlineWidth > 0)
                {
                    float thickness = 1 / deviceScale;
                    var top = baseline + 1.5f - thickness / 2;
                    RecordPath(Rectangle(left, top, left + underlineWidth, top + thickness), _transform, color, null);
                }
            }

            private void RecordNominalSpan(ManagedOpenTypeFont font, string text, float left, float baseline, uint color, float deviceScale)
            {
                if (!font.TryPlace(text, out var run)) throw new ManagedWordFontUnavailableException();
                float effectiveEm = font.Points * deviceScale;
                bool upright = _transform.M12 == 0 && _transform.M21 == 0 && _transform.M11 > 0 && _transform.M11 == _transform.M22;
                if (OperatingSystem.IsWindows() && font.Face.CanReadOutlines && upright && effectiveEm < HintedGlyphMask.OutlineThreshold)
                    RecordWindowsHintedSpan(font.Face, run, left, baseline, effectiveEm, color);
                else
                    RecordSpanPaths(font, run, left, baseline, color,
                        OperatingSystem.IsLinux() && upright && LinuxTrueTypeHinting.SupportsSize(effectiveEm), effectiveEm);
            }

            private void RecordSpanPaths(ManagedOpenTypeFont font, OpenTypeGlyphRun run, float left, float baseline,
                uint color, bool hint, float effectiveEm)
            {
                foreach (var glyph in run.Glyphs)
                {
                    if (hint && (_linuxHinted ??= new()).TryGetMask(font, glyph.Id, effectiveEm, color, out var mask))
                    {
                        RecordMask(mask, left + glyph.X, baseline);
                        continue;
                    }
                    RecordOutline(font, glyph.Id, left + glyph.X, baseline, color);
                }
            }

            private void RecordOutline(ManagedOpenTypeFont font, ushort glyph, float left, float baseline, uint color)
            {
                var path = Outline(font.Face, glyph);
                var placement = font.PlaceOutline(glyph, left, baseline);
                RecordPath(path, placement * _transform, color, null);
            }

            private void RecordWindowsHintedSpan(ManagedOpenTypeFace face, OpenTypeGlyphRun run, float left, float baseline,
                float effectiveEm, uint color)
            {
                if (_transform.M12 != 0 || _transform.M21 != 0 || _transform.M11 <= 0 || _transform.M11 != _transform.M22 ||
                    !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) ||
                    _hinted is null && !WindowsHintedGlyphs.TryCreate(out _hinted))
                    throw new ManagedWordFontUnavailableException();
                foreach (var glyph in run.Glyphs)
                {
                    if (!_hinted.TryGetMask(face, glyph.Id, effectiveEm, color, out var mask))
                        throw new ManagedWordFontUnavailableException();
                    RecordMask(mask, left + glyph.X, baseline);
                }
            }

            private void RecordMask(HintedGlyphMask mask, float left, float baseline)
            {
                if (mask.Image is not { } image) return;
                var placement = mask.Place(Vector2.Transform(new(left, baseline), _transform));
                Charge((long)image.Width * image.Height);
                _operations.Add(new(null, image, placement, _clip, null, null));
            }

            internal void DrawPositionedGlyphs(ManagedOpenTypeFont font, NativePdfGlyph[] glyphs, uint color, bool nominal,
                PresentationPrintColorConversion? printColors = null)
            {
                color = printColors?.Ink(color) ?? color;
                if (_clip.IsEmpty || color >> 24 == 0) return;
                float em = font.Points * DeviceScale;
                bool upright = nominal && _transform.M12 == 0 && _transform.M21 == 0 && _transform.M11 > 0 &&
                    _transform.M11 == _transform.M22;
                bool windows = upright && font.Face.CanReadOutlines && em < HintedGlyphMask.OutlineThreshold &&
                    OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) &&
                    (_hinted is not null || WindowsHintedGlyphs.TryCreate(out _hinted));
                bool linux = upright && OperatingSystem.IsLinux() && LinuxTrueTypeHinting.SupportsSize(em);
                foreach (var glyph in glyphs)
                {
                    float x = (float)glyph.X, y = (float)glyph.Y;
                    if (font.Face.ReadColorLayers(glyph.Id, color) is { } layers)
                    {
                        var placement = font.PlaceOutline(glyph.Id, x, y) * _transform;
                        foreach (var layer in layers)
                            RecordPath(Outline(font.Face, layer.Id), placement, printColors?.Ink(layer.Color) ?? layer.Color, null);
                    }
                    else if (windows && OperatingSystem.IsWindows() && _hinted!.TryGetMask(font.Face, glyph.Id, em, color, out var mask, _glyphCache) ||
                        linux && (_linuxHinted ??= new()).TryGetMask(font, glyph.Id, em, color, out mask, _glyphCache))
                        RecordMask(mask, x, y);
                    else
                        RecordOutline(font, glyph.Id, x, y, color);
                }
            }

            private FixedPathSegment[] Outline(ManagedOpenTypeFace face, ushort id)
            {
                if (_outlines.TryGetValue((face, id), out var path)) return path;
                if (_glyphCache?.Outline(face, id) is { } reused)
                {
                    if (reused.Length > MaximumOutlineSegments - _outlineSegments) throw new ManagedWordFontUnavailableException();
                    path = reused;
                }
                else
                {
                    if (!WordGlyphPath.TryCreate(face, id, MaximumOutlineSegments - _outlineSegments, out path))
                        throw new ManagedWordFontUnavailableException();
                    _glyphCache?.Store(face, id, path);
                }
                _outlineSegments += path.Length;
                _outlines.Add((face, id), path);
                return path;
            }

            internal void Path(FixedPathSegment[] path, uint color, float? width)
            {
                var stroke = width is { } line ? new SlideSvgStroke(color, line, SlideSvgLineCap.Butt, SlideSvgLineJoin.Miter, 4) : null;
                RecordPath(path, _transform, stroke is null ? color : null, stroke);
            }

            internal void Path(FixedPathSegment[] path, Matrix3x2 transform, uint? fill, SlideSvgStroke? stroke, bool evenOdd) =>
                RecordPath(path, transform * _transform, fill, stroke, evenOdd);

            private void RecordPath(FixedPathSegment[] path, Matrix3x2 transform, uint? fill, SlideSvgStroke? stroke, bool evenOdd = false)
            {
                if (path.Length == 0 || _clip.IsEmpty) return;
                long work = PngPageWriter.EstimateManagedPathTileWork(path, transform, fill, stroke, _clip);
                if (work == 0) return;
                Charge(work);
                _operations.Add(new(path, null, transform, _clip, fill, stroke, evenOdd));
            }

            internal void PicturePaths(GraphicsSlidePath[] paths, byte opacity)
            {
                long work = PngPageWriter.EstimatePathsTileWork(paths, _transform, _clip, opacity, _token);
                if (work == 0) return;
                Charge(work);
                _operations.Add(new(null, null, _transform, _clip, null, null, Opacity: opacity, Picture: paths));
            }

            internal void Image(double x, double y, double width, double height, RasterAsset asset, ImageCrop? crop, bool monochrome)
            {
                if (width <= 0 || height <= 0 || _clip.IsEmpty) return;
                var area = _clip.Intersect(RasterClip.Rectangle(x, y, width, height, _transform));
                if (area.IsEmpty) return;
                var key = (asset.Id, monochrome);
                if (!_images.TryGetValue(key, out var image))
                {
                    long pixels = (long)asset.PixelWidth * asset.PixelHeight;
                    if (pixels > MaximumImagePixels - _imagePixels) throw new ManagedWordFontUnavailableException();
                    image = DecodeWorksheetRaster(asset, monochrome, _token);
                    _images.Add(key, image);
                    _imagePixels += pixels;
                }
                double visibleWidth = 1 - (crop?.Left ?? 0) - (crop?.Right ?? 0);
                double visibleHeight = 1 - (crop?.Top ?? 0) - (crop?.Bottom ?? 0);
                if (!(visibleWidth > 0 && visibleHeight > 0)) throw new ManagedWordFontUnavailableException();
                double imageWidth = width / visibleWidth, imageHeight = height / visibleHeight;
                var transform = Matrix3x2.CreateScale((float)(imageWidth / image.Width), (float)(imageHeight / image.Height)) *
                    Matrix3x2.CreateTranslation((float)(x - (crop?.Left ?? 0) * imageWidth),
                        (float)(y - (crop?.Top ?? 0) * imageHeight)) * _transform;
                RecordImage(image, transform, area);
            }

            internal void Image(DecodedRaster image, LogicalBounds destination, byte opacity = 255)
            {
                if (_clip.IsEmpty) return;
                var transform = Matrix3x2.CreateScale((float)(destination.Width / image.Width), (float)(destination.Height / image.Height)) *
                    Matrix3x2.CreateTranslation((float)destination.X, (float)destination.Y) * _transform;
                RecordImage(image, transform, _clip, opacity);
            }

            private void RecordImage(DecodedRaster image, Matrix3x2 transform, RasterClip area, byte opacity = 255)
            {
                RasterPoint.CheckTransform(transform);
                Charge(PngPageWriter.EstimateManagedImageTileWork(area));
                _operations.Add(new(null, image, transform, area, null, null, Opacity: opacity));
            }

            private void Charge(long work)
            {
                if (_operations.Count >= MaximumOperations || work > FixedRasterSurface.MaximumWork - _work)
                    throw new ManagedWordFontUnavailableException();
                _work += work;
            }

            internal void DrawTile(FixedRasterSurface surface, Matrix3x2 _, CancellationToken token)
            {
                surface.Clear(_background);
                DrawOnto(surface, token);
            }

            internal void DrainTo(FixedRasterSurface surface, CancellationToken token)
            {
                DrawOnto(surface, token);
                _operations.Clear();
            }

            private void DrawOnto(FixedRasterSurface surface, CancellationToken token)
            {
                foreach (var item in _operations)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Image is { } image) surface.DrawImage(image, item.Transform, item.Clip, item.Opacity);
                    else if (item.Picture is { } paths) surface.DrawPaths(paths, item.Transform, item.Clip, item.Opacity);
                    else surface.DrawPath(item.Path!, item.Transform, item.Fill, item.Stroke, item.EvenOdd, item.Clip);
                }
            }

            public void Dispose()
            {
                if (OperatingSystem.IsWindows()) _hinted?.Dispose();
            }

            private static FixedPathSegment[] Rectangle(float left, float top, float right, float bottom) =>
            [
                new(FixedPathVerb.Move, new(left, top)), new(FixedPathVerb.Line, new(right, top)),
                new(FixedPathVerb.Line, new(right, bottom)), new(FixedPathVerb.Line, new(left, bottom)),
                new(FixedPathVerb.Close, new(left, top))
            ];
            private readonly record struct RasterOperation(FixedPathSegment[]? Path, DecodedRaster? Image,
                Matrix3x2 Transform, RasterClip Clip, uint? Fill, SlideSvgStroke? Stroke, bool EvenOdd = false, byte Opacity = 255,
                GraphicsSlidePath[]? Picture = null);
        }
    }
}
