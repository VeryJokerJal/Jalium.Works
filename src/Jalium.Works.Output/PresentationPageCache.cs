using System.Collections.Immutable;
using Jalium.Works.Engine;
using SkiaSharp;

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
        private readonly Dictionary<(Guid Document, Guid Slide), LinkedListNode<Entry>> _entries = [];
        private readonly LinkedList<Entry> _recency = [];
        private long _recorded, _reused, _bytes;
        private bool _disposed;

        internal FixedPageRenderStatistics Statistics
        {
            get { lock (_sync) return new(_recorded, _reused, _entries.Count, _bytes); }
        }

        // Recording, replay and release all run under the renderer gate. A PNG
        // writer owns a lease while it is awaiting its caller's stream.
        internal PictureLease Acquire(PresentationDocument deck, Slide slide, Func<RecordedPresentationPage> record)
        {
            var key = (deck.Id, slide.Id);
            lock (_sync)
            {
                if (!_disposed && _entries.TryGetValue(key, out var existing) && existing.Value.Matches(deck, slide))
                {
                    _recency.Remove(existing);
                    _recency.AddFirst(existing);
                    _reused++;
                    return existing.Value.Drawing.Acquire();
                }

                var recorded = record();
                var drawing = new SharedPicture(recorded.Picture, recorded.Fonts, recorded.FontManifestComplete);
                var lease = drawing.Acquire();
                _recorded++;
                if (_disposed) return lease;
                try
                {
                    var assets = slide.Objects.Where(item => item.AssetId.HasValue)
                        .Select(item => item.AssetId!.Value).Distinct().Select(id => (Id: id, Asset: deck.Assets[id])).ToArray();
                    long bytes = (long)drawing.Value.ApproximateBytesUsed + assets.Sum(pair =>
                        4L * pair.Asset.PixelWidth * pair.Asset.PixelHeight + pair.Asset.Bytes.Length);

                    if (_entries.TryGetValue(key, out var replaced)) Remove(replaced);
                    if (bytes > MaximumBytes) return lease;
                    while (_recency.Last is { } last && (_entries.Count >= MaximumPages || _bytes + bytes > MaximumBytes))
                        Remove(last);

                    var entry = new Entry(key, deck.Width, deck.Height, slide.Objects, assets, drawing, bytes);
                    _entries.Add(key, _recency.AddFirst(entry));
                    drawing.Retain();
                    _bytes += bytes;
                    return lease;
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }
        }

        private void Remove(LinkedListNode<Entry> node)
        {
            var entry = node.Value;
            _entries.Remove(entry.Key);
            _recency.Remove(node);
            _bytes -= entry.Bytes;
            entry.Drawing.Release();
        }

        public async ValueTask DisposeAsync()
        {
            await FixedLayoutRenderGate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    _disposed = true;
                    while (_recency.Last is { } last) Remove(last);
                }
            }
            finally { FixedLayoutRenderGate.Release(); }
        }

        private sealed record Entry((Guid Document, Guid Slide) Key, double Width, double Height,
            ImmutableArray<SlideObject> Objects, (Guid Id, RasterAsset Asset)[] Assets, SharedPicture Drawing, long Bytes)
        {
            internal bool Matches(PresentationDocument deck, Slide slide) => Width == deck.Width && Height == deck.Height && Objects == slide.Objects &&
                Assets.All(pair => ReferenceEquals(pair.Asset, deck.Assets.GetValueOrDefault(pair.Id)));
        }
    }

    internal sealed record RecordedPresentationPage(SKPicture Picture, ImmutableArray<FixedPageFontUse> Fonts, bool FontManifestComplete);

    internal sealed class SharedPicture(SKPicture picture, ImmutableArray<FixedPageFontUse> fonts = default, bool fontManifestComplete = true)
    {
        private int _retainers;
        internal SKPicture Value { get; } = picture;
        internal ImmutableArray<FixedPageFontUse> Fonts { get; } = fonts;
        internal bool FontManifestComplete { get; } = fontManifestComplete;

        internal PictureLease Acquire()
        {
            Retain();
            return new(this);
        }

        internal void Retain() => _retainers++;
        internal void Release()
        {
            if (--_retainers == 0) Value.Dispose();
        }
    }

    internal sealed class PictureLease(SharedPicture drawing) : IDisposable
    {
        private SharedPicture? _drawing = drawing;
        internal SKPicture Picture => _drawing?.Value ?? throw new ObjectDisposedException(nameof(PictureLease));
        internal ImmutableArray<FixedPageFontUse> Fonts => _drawing?.Fonts ?? throw new ObjectDisposedException(nameof(PictureLease));
        internal bool FontManifestComplete => _drawing?.FontManifestComplete ?? throw new ObjectDisposedException(nameof(PictureLease));

        public void Dispose()
        {
            var current = _drawing;
            _drawing = null;
            current?.Release();
        }
    }
}
