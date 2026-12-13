using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Reads the native chart attached to a slide object in the specified revision.</summary>
    public static SlideChart GetChart(WorksSession session, Guid slideId, Guid objectId, long? revision = null)
    {
        var deck = GetDocument(session, revision);
        if (deck.Slides.FirstOrDefault(slide => slide.Id == slideId) is { } slide &&
            SlideObjectTree.Find(slide.Objects, objectId) is { Source.Chart: { } chart }) return chart;
        throw new ArgumentException("找不到指定的幻灯片图表。", nameof(objectId));
    }

    /// <summary>Commits a chart data and design revision without changing the object's position.</summary>
    public static EditResult SetChart(WorksSession session, Guid slideId, Guid objectId, SlideChart chart, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(chart);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument)
            throw new ArgumentException("仅演示文稿支持幻灯片图表。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.charts",
            [new SetSlideChart(slideId, objectId, chart)]));
    }
}
