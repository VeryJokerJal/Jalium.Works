using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class SlidePictureAssets
{
    internal static IEnumerable<Guid> References(IEnumerable<SlideObject> objects)
    {
        foreach (var item in objects)
        {
            if (item.AssetId is { } raster) yield return raster;
            if (item.OriginalPictureAssetId is { } original) yield return original;
        }
    }

    internal static bool ValidOriginal(SlideObject item, ImmutableDictionary<Guid, RasterAsset> assets) =>
        item.OriginalPictureAssetId is not { } original ||
        (item is { Kind: SlideObjectKind.Image, Visual: null, AssetId: { } displayed } &&
         original != displayed && assets.ContainsKey(original));

    internal static PresentationDocument CompactCopy(PresentationDocument deck)
    {
        var originals = PresentationDocument.SourceObjects(deck.Slides, deck.Design)
            .Select(item => item.OriginalPictureAssetId).OfType<Guid>().ToHashSet();
        if (originals.Count == 0) throw new InvalidOperationException("请先压缩演示文稿中的图片。");

        var slides = deck.Slides.Select(slide => slide with { Objects = WithoutOriginals(slide.Objects) }).ToImmutableArray();
        var design = deck.Design is not { } template ? null : template with
        {
            Masters = template.Masters.Select(master => master with { Artwork = WithoutOriginals(master.Artwork) }).ToImmutableArray(),
            Layouts = template.Layouts.Select(layout => layout with { Artwork = WithoutOriginals(layout.Artwork) }).ToImmutableArray()
        };
        var remaining = References(PresentationDocument.SourceObjects(slides, design)).ToHashSet();
        return deck with { Slides = slides, Design = design, Assets = deck.Assets.RemoveRange(originals.Except(remaining)) };

        static ImmutableArray<SlideObject> WithoutOriginals(ImmutableArray<SlideObject> items) =>
            SlideObjectTree.Map(items, item => item.OriginalPictureAssetId is null ? item : item with { OriginalPictureAssetId = null });
    }
}
