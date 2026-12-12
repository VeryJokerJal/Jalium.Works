using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct FixedPageRenderStatistics(long RecordedPages, long ReusedPages,
    int RetainedPages, long EstimatedRetainedBytes);

public static partial class DocumentOutput
{
    internal sealed class PresentationPageCache : IAsyncDisposable
    {
        private readonly object _sync = new();
        private readonly RenderCache<(Guid Document, Guid Slide, bool Managed), Entry> _entries = new(new(32, 48L << 20));
        private long _recorded;
        private bool _disposed;

        internal FixedPageRenderStatistics Statistics
        {
            get
            {
                lock (_sync)
                {
                    var data = _entries.Statistics;
                    return new(_recorded, data.Hits, data.RetainedEntries, data.EstimatedRetainedBytes);
                }
            }
        }

        internal RenderCacheStatistics CacheStatistics
        {
            get { lock (_sync) return _entries.Statistics; }
        }

        internal void Configure(RenderCacheBudget budget)
        {
            lock (_sync) _entries.Configure(budget);
        }

        internal void Clear()
        {
            lock (_sync) _entries.Clear();
        }

        internal void InvalidateChanged(PresentationDocument deck)
        {
            lock (_sync)
            {
                _entries.InvalidateWhere(entry => entry.DocumentId == deck.Id &&
                    (deck.Slides.FirstOrDefault(slide => slide.Id == entry.SlideId) is not { } current ||
                     !entry.Matches(deck, current)));
            }
        }

        internal RecordedPresentationPage Acquire(PresentationDocument deck, Slide slide, Func<RecordedPresentationPage> record)
        {
            var key = (deck.Id, slide.Id, false);
            lock (_sync)
            {
                if (!_disposed && _entries.TryGet(key, out var existing, entry => entry.Matches(deck, slide)))
                    return existing.Drawing!;

                var recorded = record();
                _recorded++;
                if (!_disposed) Remember(deck, slide, key, recorded.Drawing.EstimatedBytes, recorded, null);
                return recorded;
            }
        }

        internal GraphicsSlideScene? PeekGraphics(PresentationDocument deck, Slide slide)
        {
            lock (_sync)
                return !_disposed && _entries.TryGet((deck.Id, slide.Id, true), out var entry, item => item.Matches(deck, slide), peek: true)
                    ? entry.Graphics : null;
        }

        internal void UseGraphics(PresentationDocument deck, Slide slide, GraphicsSlideScene scene, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var key = (deck.Id, slide.Id, true);
            lock (_sync)
            {
                if (!_disposed && _entries.TryGet(key, out _, entry => entry.Matches(deck, slide))) return;
                _recorded++;
                if (!_disposed) Remember(deck, slide, key, scene.EstimatedDrawingBytes, null, scene);
            }
        }

        private void Remember(PresentationDocument deck, Slide slide, (Guid, Guid, bool) key, long drawingBytes,
            RecordedPresentationPage? drawing, GraphicsSlideScene? graphics)
        {
            var objects = slide.DrawingObjects;
            var raster = objects.Select(item => item.AssetId).OfType<Guid>()
                .Concat(objects.SelectMany(SlidePictureAssets.EffectiveBullets).Select(picture => picture.AssetId))
                .Distinct().Select(id => (Id: id, Asset: deck.Assets[id])).ToArray();
            var vector = slide.DrawingObjects.Where(item => item.Visual is not null).Select(item => item.Visual!.AssetId)
                .Distinct().Select(id => (Id: id, Asset: deck.VisualAssets[id])).ToArray();
            long bytes = drawingBytes + raster.Sum(pair => pair.Asset.Bytes.Length +
                (drawing is null ? 0 : 4L * pair.Asset.PixelWidth * pair.Asset.PixelHeight)) +
                vector.Sum(pair => (long)pair.Asset.Bytes.Length);

            var entry = new Entry(deck.Id, slide.Id, deck.Width, deck.Height, slide.Objects, slide.InheritedArtwork, raster, vector, drawing, graphics);
            _entries.Store(key, entry, bytes);
        }

        public ValueTask DisposeAsync()
        {
            lock (_sync)
            {
                _disposed = true;
                _entries.Clear();
            }
            return ValueTask.CompletedTask;
        }

        private sealed record Entry(Guid DocumentId, Guid SlideId, double Width, double Height,
            ImmutableArray<SlideObject> Objects, ImmutableArray<SlideObject> Artwork, (Guid Id, RasterAsset Asset)[] Assets, (Guid Id, SlideVisualAsset Asset)[] VisualAssets,
            RecordedPresentationPage? Drawing, GraphicsSlideScene? Graphics)
        {
            internal bool Matches(PresentationDocument deck, Slide slide) => Width == deck.Width && Height == deck.Height && Objects == slide.Objects &&
                Artwork == slide.InheritedArtwork &&
                Assets.All(pair => ReferenceEquals(pair.Asset, deck.Assets.GetValueOrDefault(pair.Id))) &&
                VisualAssets.All(pair => ReferenceEquals(pair.Asset, deck.VisualAssets.GetValueOrDefault(pair.Id)));
        }
    }

    internal sealed record RecordedPresentationPage(FixedPageRecording Drawing, ImmutableArray<FixedPageFontUse> Fonts, bool FontManifestComplete);
}
