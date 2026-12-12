using System.Runtime.InteropServices;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk.UI;

/// <summary>Control-owned decoded pictures. Access this on the editor's UI thread.</summary>
public interface IRasterImageCache
{
    RenderCacheStatistics Statistics { get; }
    void Configure(RenderCacheBudget budget);
    void Clear();
}

public sealed class RasterImageStore : IRasterImageCache, IDisposable
{
    private sealed record Picture(Guid Id, BitmapImage Bitmap);
    private readonly RenderCache<Guid, Picture> _decoded;
    private readonly HashSet<Guid> _failed = [];
    private IReadOnlyDictionary<Guid, RasterAsset>? _assets;

    public RasterImageStore() : this(null) { }

    internal RasterImageStore(Action<BitmapImage>? releaseDerived)
    {
        _decoded = new(new(16, 48L << 20), picture =>
        {
            releaseDerived?.Invoke(picture.Bitmap);
            picture.Bitmap.ReclaimIdleResources();
            picture.Bitmap.Dispose();
        });
    }

    internal bool Retains(Guid id) => _decoded.TryGet(id, out _, peek: true);

    public RenderCacheStatistics Statistics => _decoded.Statistics;
    public void Configure(RenderCacheBudget budget) => _decoded.Configure(budget);

    internal void Update(IReadOnlyDictionary<Guid, RasterAsset> assets)
    {
        _assets = assets;
        // RasterAsset identifiers are validated content digests.
        _decoded.InvalidateWhere(picture => !assets.ContainsKey(picture.Id));
        _failed.RemoveWhere(id => !assets.ContainsKey(id));
    }

    internal BitmapImage? Get(Guid id)
    {
        if (_decoded.TryGet(id, out var picture)) return picture.Bitmap;
        if (_assets is null || !_assets.TryGetValue(id, out var asset) || _failed.Contains(id))
            return null;
        BitmapImage? bitmap = null;
        try
        {
            using var stream = new MemoryStream(ImmutableCollectionsMarshal.AsArray(asset.Bytes)!, writable: false);
            bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.DecodePixelWidth = Math.Min(asset.PixelWidth, 1300);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                bitmap.Dispose();
                _failed.Add(id);
                return null;
            }
            long pixels = bitmap.RawPixelData?.LongLength ?? checked(4L * bitmap.PixelWidth * bitmap.PixelHeight);
            _decoded.Store(id, new(id, bitmap), pixels + (bitmap.ImageData?.LongLength ?? 0));
            return bitmap;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            bitmap?.Dispose();
            _failed.Add(id);
            return null;
        }
    }

    public void Clear()
    {
        _decoded.Clear();
        _failed.Clear();
    }

    public void Dispose()
    {
        Clear();
        _assets = null;
    }
}
