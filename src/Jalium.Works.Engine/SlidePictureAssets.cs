using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class SlidePictureAssets
{
    internal static IEnumerable<Guid> References(IEnumerable<SlideObject> objects, PresentationDesign? design = null)
    {
        foreach (var item in objects)
        {
            if (item.AssetId is { } raster) yield return raster;
            if (item.OriginalPictureAssetId is { } original) yield return original;
            foreach (var picture in Bullets(item)) yield return picture.AssetId;
        }
        if (design is not null)
            foreach (var picture in Bullets(design)) yield return picture.AssetId;
    }

    internal static IEnumerable<SlidePictureBullet> Bullets(SlideObject item)
    {
        foreach (var picture in Bullets(item.Design?.Paragraphs)) yield return picture;
        foreach (var text in TextBodies(item))
            foreach (var picture in Bullets(text)) yield return picture;
    }

    internal static IEnumerable<SlidePictureBullet> EffectiveBullets(SlideObject item) =>
        TextBodies(item).SelectMany(text => text.Paragraphs).Select(paragraph => paragraph.PictureBullet).OfType<SlidePictureBullet>();

    internal static IEnumerable<SlidePictureBullet> Bullets(SlideTable table) =>
        TableTextBodies(table).SelectMany(text => Bullets(text));

    private static IEnumerable<SlideRichText> TableTextBodies(SlideTable table) =>
        table.Rows.SelectMany(row => row.Cells).Select(cell => cell.RichText).OfType<SlideRichText>();

    private static IEnumerable<SlideRichText> TextBodies(SlideObject item)
    {
        if (item.RichText is { } text) yield return text;
        if (item.Table is { } table)
            foreach (var rich in TableTextBodies(table)) yield return rich;
    }

    internal static IEnumerable<SlidePictureBullet> Bullets(PresentationDesign design)
    {
        foreach (var picture in Bullets(design.DefaultParagraphs)) yield return picture;
        foreach (var master in design.Masters)
        {
            foreach (var picture in Bullets(master.TitleStyle?.Paragraphs)) yield return picture;
            foreach (var picture in Bullets(master.BodyStyle?.Paragraphs)) yield return picture;
            foreach (var picture in Bullets(master.OtherStyle?.Paragraphs)) yield return picture;
            foreach (var placeholder in master.Placeholders)
                foreach (var picture in Bullets(placeholder.Formatting.Paragraphs)) yield return picture;
        }
        foreach (var layout in design.Layouts)
            foreach (var placeholder in layout.Placeholders)
                foreach (var picture in Bullets(placeholder.Formatting.Paragraphs)) yield return picture;
    }

    private static IEnumerable<SlidePictureBullet> Bullets(ImmutableDictionary<int, SlideParagraphFormatting>? styles) =>
        styles?.Values.Select(format => format.Bullet?.PictureBullet).OfType<SlidePictureBullet>() ?? [];

    private static IEnumerable<SlidePictureBullet> Bullets(SlideRichText text)
    {
        foreach (var paragraph in text.Paragraphs)
        {
            if (paragraph.PictureBullet is { } picture) yield return picture;
            if (paragraph.Placeholder?.Local?.Bullet?.PictureBullet is { } local && local != paragraph.PictureBullet)
                yield return local;
        }
    }

    internal static void ValidateBullets(IEnumerable<SlidePictureBullet> bullets, ImmutableDictionary<Guid, RasterAsset> assets)
    {
        foreach (var picture in bullets)
            if (!picture.IsValid || !assets.TryGetValue(picture.AssetId, out var asset) || asset is null ||
                picture.AspectRatio != (double)asset.PixelWidth / asset.PixelHeight)
                throw new InvalidDataException("图片项目符号缺少对应的图片资源，或与原图比例不一致。");
    }

    internal static bool ValidOriginal(SlideObject item, ImmutableDictionary<Guid, RasterAsset> assets) =>
        item.OriginalPictureAssetId is not { } original ||
        (item is { Kind: SlideObjectKind.Image, Visual: null, AssetId: { } displayed } &&
         original != displayed && assets.ContainsKey(original));

    internal static PresentationDocument CompactCopy(PresentationDocument deck)
    {
        var originals = deck.SourceObjects(deck.Slides, deck.Design)
            .Select(item => item.OriginalPictureAssetId).OfType<Guid>().ToHashSet();
        if (originals.Count == 0) throw new InvalidOperationException("请先压缩演示文稿中的图片。");

        var slides = deck.Slides.Select(slide => slide with { Objects = WithoutOriginals(slide.Objects) }).ToImmutableArray();
        var design = deck.Design is not { } template ? null : template with
        {
            Masters = template.Masters.Select(master => master with { Artwork = WithoutOriginals(master.Artwork) }).ToImmutableArray(),
            Layouts = template.Layouts.Select(layout => layout with { Artwork = WithoutOriginals(layout.Artwork) }).ToImmutableArray()
        };
        var compact = deck with
        {
            Slides = slides, Design = design,
            HandoutMaster = WithoutMasterOriginals(deck.HandoutMaster),
            NotesMaster = WithoutMasterOriginals(deck.NotesMaster)
        };
        var remaining = References(compact.SourceObjects(slides, design), design).ToHashSet();
        return compact with { Assets = deck.Assets.RemoveRange(originals.Except(remaining)) };

        static PresentationPrintMaster? WithoutMasterOriginals(PresentationPrintMaster? master) =>
            master is null ? null : master with { Artwork = WithoutOriginals(master.Artwork) };

        static ImmutableArray<SlideObject> WithoutOriginals(ImmutableArray<SlideObject> items) =>
            SlideObjectTree.Map(items, item => item.OriginalPictureAssetId is null ? item : item with { OriginalPictureAssetId = null });
    }
}
