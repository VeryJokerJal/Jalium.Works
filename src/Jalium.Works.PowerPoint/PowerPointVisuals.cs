using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public enum SlideVisualDisplay { Vector, Poster, Placeholder }

public static partial class PowerPointSdk
{
    /// <summary>Gets slide objects with an embedded original vector or three-dimensional source.</summary>
    public static ImmutableArray<SlideObject> GetVisuals(WorksSession session, Guid slideId, long? revision = null) =>
        VisualSlide(GetDocument(session, revision), slideId).Objects.Where(item => item.Visual is not null).ToImmutableArray();

    /// <summary>Atomically inserts an SVG or a static-preview GLB object, including its original bytes and compatibility artwork.</summary>
    public static EditResult InsertVisual(WorksSession session, Guid slideId, SlideVisualAsset asset, RasterAsset? poster = null,
        LogicalBounds? bounds = null, string alternateText = "", long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var deck = GetDocument(session, snapshot.Revision);
        var slide = VisualSlide(deck, slideId);
        var (shape, preview) = CreateVisualShape(deck, asset, poster, bounds, alternateText);
        var slides = deck.Slides.Replace(slide, slide with { Objects = slide.Objects.Add(shape) });
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.visual.insert",
            [new SetSlides(slides, preview is null ? [] : [preview], AddVisualAssets: [asset])]));
    }

    public static SlideVisualDisplay GetVisualDisplay(WorksSession session, Guid slideId, Guid objectId, long? revision = null)
    {
        var deck = GetDocument(session, revision);
        var item = VisualSlide(deck, slideId).Objects.FirstOrDefault(value => value.Id == objectId && value.Visual is not null)
            ?? throw new ArgumentException("未找到包含原始图形资源的对象。", nameof(objectId));
        return VisualDisplay(deck, item);
    }

    internal static SlideVisualDisplay VisualDisplay(PresentationDocument deck, SlideObject item) =>
        item.Visual is { Kind: SlideVisualKind.Svg } svg && !SlideSvgDrawing.Read(deck.VisualAssets[svg.AssetId].Bytes.AsSpan()).Limited
            ? SlideVisualDisplay.Vector : item.AssetId is not null ? SlideVisualDisplay.Poster : SlideVisualDisplay.Placeholder;

    internal static (SlideObject Shape, RasterAsset? Poster) CreateVisualShape(PresentationDocument deck, SlideVisualAsset asset,
        RasterAsset? poster, LogicalBounds? bounds, string alternateText)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var svg = asset.Kind == SlideVisualKind.Svg ? SlideSvgDrawing.Read(asset.Bytes.AsSpan()) : null;
        poster ??= svg is null ? null : DocumentOutput.CreateSlideSvgPoster(svg);
        if (asset.Kind == SlideVisualKind.Model3D && poster is null)
            throw new ArgumentException("三维模型需要 PNG 或 JPEG 静态预览图。", nameof(poster));
        double w = svg?.Width ?? poster!.PixelWidth, h = svg?.Height ?? poster!.PixelHeight;
        return (new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, bounds ?? VisualBounds(deck, w, h), AssetId: poster?.Id,
            AlternateText: alternateText) { Visual = new(asset.Kind, asset.Id) }, poster);
    }

    internal static LogicalBounds VisualBounds(PresentationDocument deck, double width, double height)
    {
        double scale = Math.Min(deck.Width * .56 / width, deck.Height * .62 / height);
        double w = Math.Max(1, width * scale), h = Math.Max(1, height * scale);
        return new((deck.Width - w) / 2, (deck.Height - h) / 2, w, h);
    }

    private static Slide VisualSlide(PresentationDocument deck, Guid id) => deck.Slides.FirstOrDefault(value => value.Id == id)
        ?? throw new ArgumentException("演示文稿没有此幻灯片。", nameof(id));
}
