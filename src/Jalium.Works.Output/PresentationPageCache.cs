using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct FixedPageRenderStatistics(long RecordedPages, long ReusedPages,
    int RetainedPages, long EstimatedRetainedBytes);

public static partial class DocumentOutput
{
    internal sealed class PresentationPageCache : IAsyncDisposable
    {
        private const int MaximumPages = 32;
        private const long MaximumBytes = 48 * 1024 * 1024;
        private readonly object _sync = new();
        private readonly Dictionary<(Guid Document, Guid Slide, bool Managed), LinkedListNode<Entry>> _entries = [];
        private readonly LinkedList<Entry> _recency = [];
        private long _recorded, _reused, _bytes;
        private bool _disposed;

        internal FixedPageRenderStatistics Statistics
        {
            get { lock (_sync) return new(_recorded, _reused, _entries.Count, _bytes); }
        }

        internal RecordedPresentationPage Acquire(PresentationDocument deck, Slide slide, Func<RecordedPresentationPage> record)
        {
            var key = (deck.Id, slide.Id, false);
            lock (_sync)
            {
                if (!_disposed && _entries.TryGetValue(key, out var existing) && existing.Value.Matches(deck, slide))
                {
                    Touch(existing);
                    return existing.Value.Drawing!;
                }

                var recorded = record();
                _recorded++;
                if (!_disposed) Remember(deck, slide, key, recorded.Drawing.EstimatedBytes, recorded, null);
                return recorded;
            }
        }

        internal GraphicsSlideScene? PeekGraphics(PresentationDocument deck, Slide slide)
        {
            lock (_sync)
                return !_disposed && _entries.TryGetValue((deck.Id, slide.Id, true), out var entry) && entry.Value.Matches(deck, slide)
                    ? entry.Value.Graphics : null;
        }

        internal void UseGraphics(PresentationDocument deck, Slide slide, GraphicsSlideScene scene, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var key = (deck.Id, slide.Id, true);
            lock (_sync)
            {
                if (!_disposed && _entries.TryGetValue(key, out var existing) && existing.Value.Matches(deck, slide))
                {
                    Touch(existing);
                    return;
                }
                _recorded++;
                if (!_disposed) Remember(deck, slide, key, scene.EstimatedDrawingBytes, null, scene);
            }
        }

        private void Touch(LinkedListNode<Entry> node)
        {
            _recency.Remove(node);
            _recency.AddFirst(node);
            _reused++;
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

            if (_entries.TryGetValue(key, out var replaced)) Remove(replaced);
            if (bytes > MaximumBytes) return;
            while (_recency.Last is { } last && (_entries.Count >= MaximumPages || _bytes + bytes > MaximumBytes))
                Remove(last);

            var entry = new Entry(key, deck.Width, deck.Height, slide.Objects, slide.InheritedArtwork, raster, vector, drawing, graphics, bytes);
            _entries.Add(key, _recency.AddFirst(entry));
            _bytes += bytes;
        }

        private void Remove(LinkedListNode<Entry> node)
        {
            var entry = node.Value;
            _entries.Remove(entry.Key);
            _recency.Remove(node);
            _bytes -= entry.Bytes;
        }

        public ValueTask DisposeAsync()
        {
            lock (_sync)
            {
                _disposed = true;
                while (_recency.Last is { } last) Remove(last);
            }
            return ValueTask.CompletedTask;
        }

        private sealed record Entry((Guid Document, Guid Slide, bool Managed) Key, double Width, double Height,
            ImmutableArray<SlideObject> Objects, ImmutableArray<SlideObject> Artwork, (Guid Id, RasterAsset Asset)[] Assets, (Guid Id, SlideVisualAsset Asset)[] VisualAssets,
            RecordedPresentationPage? Drawing, GraphicsSlideScene? Graphics, long Bytes)
        {
            internal bool Matches(PresentationDocument deck, Slide slide) => Width == deck.Width && Height == deck.Height && Objects == slide.Objects &&
                Artwork == slide.InheritedArtwork &&
                Assets.All(pair => ReferenceEquals(pair.Asset, deck.Assets.GetValueOrDefault(pair.Id))) &&
                VisualAssets.All(pair => ReferenceEquals(pair.Asset, deck.VisualAssets.GetValueOrDefault(pair.Id)));
        }
    }

    internal sealed record RecordedPresentationPage(FixedPageRecording Drawing, ImmutableArray<FixedPageFontUse> Fonts, bool FontManifestComplete);
}
