using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal readonly record struct VideoPart(Matrix3x2 Transform, double Opacity);
    internal readonly record struct VideoLayer(SlideObject Item, Matrix3x2 Transform, double Opacity,
        IReadOnlyDictionary<SlideAnimationPart, VideoPart>? Parts = null, DecodedRaster? Media = null, double? Corner = null);

    /// <summary>Paints an animation sample in slide coordinates using the fixed-output renderer.</summary>
    internal sealed class VideoRenderer : IDisposable
    {
        private readonly PageRenderer _renderer;
        private readonly PngPageReceipt _receipt;
        private readonly CancellationToken _token;
        private readonly int _width, _height;
        private DecodedRaster? _matted;
        private FixedRasterSurface? _layer;

        internal VideoRenderer(DocumentSnapshot snapshot, int width, int height, CancellationToken token)
        {
            _width = width;
            _height = height;
            _token = token;
            var deck = (PresentationDocument)snapshot.Document;
            double scale = Math.Min(width / deck.Width, height / deck.Height);
            _receipt = new(snapshot.Revision, 1, scale * 72, Math.Clamp((int)Math.Round(deck.Width * scale), 1, width),
                Math.Clamp((int)Math.Round(deck.Height * scale), 1, height), new(0, 0, deck.Width, deck.Height), PngBackground.Document);
            _renderer = new(snapshot, token, culture: CultureInfo.InvariantCulture);
        }

        internal FixedRasterSurface Surface() => new(_receipt.PixelWidth, _receipt.PixelHeight);

        internal void Paint(FixedRasterSurface surface, IEnumerable<VideoLayer> layers,
            string? background, string? previous = null, double progress = 1)
        {
            uint color = FixedPageColor.Parse(background, FixedPageColor.White);
            if (progress < 1)
            {
                uint from = FixedPageColor.Parse(previous, FixedPageColor.White);
                color = 0xff000000 | Channel(16) | Channel(8) | Channel(0);
                uint Channel(int shift) => (uint)Math.Round(((from >> shift) & 255) * (1 - progress) +
                    ((color >> shift) & 255) * progress) << shift;
            }
            surface.Clear(color | 0xff000000);
            foreach (var layer in layers)
            {
                _token.ThrowIfCancellationRequested();
                if (layer.Opacity <= 0 || layer.Item.Hidden) continue;
                var target = surface;
                if (layer.Opacity < 1)
                {
                    target = _layer ??= Surface();
                    target.Clear(0);
                }
                _renderer.PaintVideoLayer(target, _receipt, layer);
                if (target != surface) surface.CompositeLayer(target, layer.Opacity, _token);
            }
        }

        internal byte[] Encode(FixedRasterSurface surface, int maximumBytes)
        {
            _token.ThrowIfCancellationRequested();
            var image = surface.BorrowImage();
            if (image.Width != _width || image.Height != _height)
            {
                if (_matted is null)
                {
                    var matte = new FixedRasterSurface(_width, _height);
                    matte.Clear(0xff000000);
                    _matted = matte.BorrowImage();
                }
                int offset = ((_height - image.Height) / 2 * _width + (_width - image.Width) / 2) * 4;
                for (int y = 0; y < image.Height; y++)
                    image.Pixels.AsSpan(y * image.Width * 4, image.Width * 4).CopyTo(_matted.Pixels.AsSpan(offset + y * _width * 4));
                image = _matted;
            }
            return ManagedJpegPicture.Encode(image, [], maximumBytes, _token) ??
                throw new InvalidDataException("视频帧超过 JPEG 编码上限，请降低分辨率。");
        }

        public void Dispose() => _renderer.Dispose();
    }

    private sealed partial class PageRenderer
    {
        private readonly record struct RecordedObject(SlideObject Item, FixedPageRecording Drawing, long Bytes);
        private Dictionary<Guid, RecordedObject>? _videoCache;
        private long _videoBytes;
        private FixedRasterSurface? _buildLayer;

        internal void PaintVideoLayer(FixedRasterSurface surface, PngPageReceipt receipt, VideoLayer layer)
        {
            var deck = (PresentationDocument)snapshot.Document;
            using var raster = new ManagedPageRaster(receipt, deck.Width, deck.Height, 0, token);
            var canvas = new RasterPageCanvas(raster);
            raster.Transform(layer.Transform);
            var item = layer.Item;
            if (layer is { Media: not null } or { Parts.Count: > 0 } or { Corner: not null })
            {
                var build = new VideoBuild(this, surface, raster, layer);
                RenderSlide(canvas, deck, new(Guid.Empty, null, [item]), build: build);
            }
            else
            {
                const long cacheLimit = 32 * 1024 * 1024;
                _videoCache ??= [];
                if (!_videoCache.TryGetValue(item.Id, out var cached) || cached.Item != item)
                {
                    _videoBytes -= cached.Bytes;
                    _videoCache.Remove(item.Id);
                    var drawing = RecordSlide(deck, new(Guid.Empty, null, [item])).Drawing;
                    long bytes = drawing.EstimatedBytes + drawing.ImageBytes;
                    cached = new(item, drawing, bytes);
                    if (bytes <= cacheLimit)
                    {
                        if (_videoBytes + bytes > cacheLimit || _videoCache.Count >= 1024)
                        {
                            _videoCache.Clear();
                            _videoBytes = 0;
                        }
                        _videoCache.Add(item.Id, cached);
                        _videoBytes += bytes;
                    }
                }
                cached.Drawing.Replay(canvas, token);
            }
            raster.VerifyState();
            raster.DrainTo(surface, token);
        }

        // A part is composited once, so overlapping glyphs and chart marks fade as a group.
        private sealed class VideoBuild(PageRenderer owner, FixedRasterSurface target, ManagedPageRaster raster, VideoLayer layer)
        {
            internal DecodedRaster? Media => layer.Media;
            internal double? Corner => layer.Corner;

            internal IDisposable? BeginChart(SlideAnimationPart part) => Begin(part, true);

            internal IDisposable? Begin(SlideAnimationPart part, bool chart = false)
            {
                if (layer.Parts is null || !layer.Parts.TryGetValue(part, out var pose) ||
                    (pose.Transform.IsIdentity && pose.Opacity >= 1)) return null;

                var matrix = pose.Transform;
                if (chart && !matrix.IsIdentity)
                {
                    var b = layer.Item.Bounds;
                    var toPage = Matrix3x2.CreateScale((float)(b.Width / Math.Max(180, b.Width)),
                        (float)(b.Height / Math.Max(180, b.Height))) * Matrix3x2.CreateTranslation((float)b.X, (float)b.Y);
                    if (!Matrix3x2.Invert(toPage, out var toChart)) throw new InvalidDataException("图表尺寸无效。");
                    matrix = toPage * matrix * toChart;
                }

                raster.Save();
                raster.Transform(matrix);
                if (pose.Opacity <= 0) raster.Clip(0, 0, 0, 0);
                else if (pose.Opacity < 1) raster.DrainTo(target, owner.Cancellation);
                return new PartScope(this, pose.Opacity);
            }

            private void End(double opacity)
            {
                raster.Restore();
                if (opacity is > 0 and < 1)
                {
                    var scratch = owner._buildLayer ??= new(raster.Receipt.PixelWidth, raster.Receipt.PixelHeight);
                    scratch.Clear(0);
                    raster.DrainTo(scratch, owner.Cancellation);
                    target.CompositeLayer(scratch, opacity, owner.Cancellation);
                }
            }

            private sealed class PartScope(VideoBuild build, double opacity) : IDisposable
            {
                public void Dispose() => build.End(opacity);
            }
        }
    }
}
