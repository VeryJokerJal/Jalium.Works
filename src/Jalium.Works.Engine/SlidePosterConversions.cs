using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class SlidePosterConversions
{
    internal static bool TryGetPoster(PresentationDocument deck, Slide slide, Guid objectId,
        out SlideObject? picture, out RasterAsset? poster)
    {
        picture = SlideObjectTree.Find(slide.Objects, objectId) is { IsVisible: true } location ? location.Source : null;
        poster = picture?.AssetId is { } id ? deck.Assets.GetValueOrDefault(id) : null;
        if (picture is not { Kind: SlideObjectKind.Image, Visual: { } visual } || poster is null ||
            !deck.VisualAssets.TryGetValue(visual.AssetId, out var asset))
            return false;

        return visual.Kind == SlideVisualKind.Model3D ||
            visual.Kind == SlideVisualKind.Svg && SlideSvgDrawing.Read(asset.Bytes.AsSpan()).Limited;
    }

    // Original Office files stay available when an editable visual has been replaced by pixels.
    internal static ImmutableArray<CompatibilityNotice> SaveNotices(PresentationDocument original, PresentationDocument revised)
    {
        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        var sourceSlides = original.Slides.ToDictionary(slide => slide.Id);
        foreach (var slide in revised.Slides)
        {
            if (!sourceSlides.TryGetValue(slide.Id, out var before) || ReferenceEquals(before, slide)) continue;
            var visuals = SlideObjectTree.All(before.Objects).Where(item => item.Visual is not null)
                .ToDictionary(item => item.Id);
            if (visuals.Count == 0) continue;

            foreach (var item in SlideObjectTree.All(slide.Objects))
            {
                if (item is not { Kind: SlideObjectKind.Image, Visual: null, AssetId: not null } ||
                    !visuals.TryGetValue(item.Id, out var old))
                    continue;

                string type = old.Visual!.Kind == SlideVisualKind.Model3D ? "三维模型" : "SVG 矢量图";
                notices.Add(new("PPT-POSTER-CONVERSION", item.Name ?? type, CompatibilityImpact.PotentialLoss,
                    $"该{type}已转为静态图片。请将结果另存为兼容副本，在原始文件中保留原对象。")
                {
                    Targets = [new(slide.Id, item.Id)]
                });
            }
        }
        return notices.ToImmutable();
    }
}
