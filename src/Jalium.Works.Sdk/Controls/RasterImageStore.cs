using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

public sealed class RasterImageStore : IDisposable
{
    private readonly Dictionary<Guid, BitmapImage> _decoded = [];
    private readonly HashSet<Guid> _failed = [];
    private IReadOnlyDictionary<Guid, RasterAsset>? _assets;

    internal void Update(IReadOnlyDictionary<Guid, RasterAsset> assets)
    {
        _assets = assets;
        foreach (var key in _decoded.Keys.Where(id => !assets.ContainsKey(id)).ToList())
            if (_decoded.Remove(key, out var removed))
                removed.Dispose();
        _failed.RemoveWhere(id => !assets.ContainsKey(id));
    }

    internal BitmapImage? Get(Guid id)
    {
        if (_decoded.TryGetValue(id, out var bitmap))
            return bitmap;
        if (_assets is null || !_assets.TryGetValue(id, out var asset) || _failed.Contains(id))
            return null;
        try
        {
            if (_decoded.Count >= 16)
            {
                var oldest = _decoded.First();
                _decoded.Remove(oldest.Key);
                oldest.Value.Dispose();
            }
            using var stream = new MemoryStream(asset.Bytes.ToArray(), writable: false);
            bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.DecodePixelWidth = Math.Min(asset.PixelWidth, 1300);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            if (bitmap.PixelWidth <= 0)
            {
                bitmap.Dispose();
                _failed.Add(id);
                return null;
            }
            return _decoded[id] = bitmap;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _failed.Add(id);
            return null;
        }
    }

    public void Dispose()
    {
        foreach (var image in _decoded.Values) image.Dispose();
        _decoded.Clear();
        _failed.Clear();
        _assets = null;
    }
}
