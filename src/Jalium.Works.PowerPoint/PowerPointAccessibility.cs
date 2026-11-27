using System.Collections.Immutable;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Gets the authored object order at a revision. Decorative objects are omitted by default.</summary>
    public static ImmutableArray<SlideObject> GetReadingOrder(WorksSession session, Guid slideId, bool includeDecorative = false,
        long? revision = null)
    {
        var slide = GetDocument(session, revision).Slides.FirstOrDefault(item => item.Id == slideId)
            ?? throw new ArgumentException("找不到指定的幻灯片。", nameof(slideId));
        var order = SlideReadingOrder.Resolve(slide);
        return includeDecorative ? order : order.Where(item => !item.IsDecorative).ToImmutableArray();
    }

    /// <summary>Sets an independent reading order without moving or repainting objects in a different order.</summary>
    public static EditResult SetReadingOrder(WorksSession session, Guid slideId, ImmutableArray<Guid> orderedObjects,
        long? expectedRevision = null) => EditAccessibility(session, slideId, expectedRevision, slide => WithReadingOrder(slide, orderedObjects));

    internal static Slide WithReadingOrder(Slide slide, ImmutableArray<Guid> orderedObjects)
    {
        if (orderedObjects.IsDefault || orderedObjects.Length != slide.Objects.Length ||
            !orderedObjects.ToHashSet().SetEquals(slide.Objects.Select(item => item.Id)))
            throw new ArgumentException("阅读顺序必须包含此幻灯片的所有对象，每个对象出现一次。", nameof(orderedObjects));
        return SlideReadingOrder.Resolve(slide).Select(item => item.Id).SequenceEqual(orderedObjects)
            ? slide : slide with { ReadingOrder = orderedObjects };
    }

    /// <summary>Sets a native description and decorative flag for a slide object.</summary>
    public static EditResult SetObjectAccessibility(WorksSession session, Guid slideId, Guid objectId, string alternateText,
        bool decorative, long? expectedRevision = null) => EditAccessibility(session, slideId, expectedRevision,
            slide => WithObjectAccessibility(slide, objectId, alternateText, decorative));

    internal static Slide WithObjectAccessibility(Slide slide, Guid objectId, string alternateText, bool decorative)
    {
        ArgumentNullException.ThrowIfNull(alternateText);
        if (alternateText.Length > 4096)
            throw new ArgumentException("替代文字最多可包含 4096 个字符。", nameof(alternateText));
        try { XmlConvert.VerifyXmlChars(alternateText); }
        catch (XmlException error) { throw new ArgumentException("替代文字包含无法写入的字符。", nameof(alternateText), error); }
        var item = slide.Objects.FirstOrDefault(item => item.Id == objectId)
            ?? throw new ArgumentException("找不到指定的幻灯片对象。", nameof(objectId));
        return item.AlternateText == alternateText && item.IsDecorative == decorative
            ? slide : slide with { Objects = slide.Objects.Replace(item, item with { AlternateText = alternateText, IsDecorative = decorative }) };
    }

    private static EditResult EditAccessibility(WorksSession session, Guid slideId, long? revision, Func<Slide, Slide> edit)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("仅演示文稿支持幻灯片阅读顺序。", nameof(session));
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId)
            ?? throw new ArgumentException("找不到指定的幻灯片。", nameof(slideId));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.accessibility",
            [new SetSlides(deck.Slides.Replace(slide, edit(slide)))]));
    }
}
