using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.PowerPoint;

public sealed partial class SlideArtwork
{
    public static readonly DependencyProperty VisualAssetsProperty = VisualProperty(nameof(VisualAssets), typeof(IReadOnlyDictionary<Guid, SlideVisualAsset>), null);
    public IReadOnlyDictionary<Guid, SlideVisualAsset>? VisualAssets
    {
        get => GetValue(VisualAssetsProperty) as IReadOnlyDictionary<Guid, SlideVisualAsset>;
        set => SetValue(VisualAssetsProperty, value);
    }

    private readonly Dictionary<Guid, SvgArtwork?> _vectors = [];

    private bool DrawVector(DrawingContext context, SlideObject item, Rect bounds, double opacity)
    {
        if (item.Visual is not { Kind: SlideVisualKind.Svg } visual || VisualAssets is not { } assets ||
            !assets.TryGetValue(visual.AssetId, out var asset))
            return false;
        if (!_vectors.TryGetValue(visual.AssetId, out var artwork))
        {
            if (_vectors.Count >= 16) _vectors.Clear();
            artwork = SvgArtwork.Prepare(SlideSvgDrawing.Read(asset.Bytes.AsSpan()));
            _vectors.Add(visual.AssetId, artwork);
        }
        return artwork?.Draw(context, bounds, item.Crop, opacity) == true;
    }
}
