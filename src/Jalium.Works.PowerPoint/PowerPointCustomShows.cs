using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Replaces the named presentation orders and selects the default in one undoable edit.</summary>
    public static EditResult SetCustomShows(WorksSession session, ImmutableArray<PresentationCustomShow> shows,
        Guid? defaultShowId = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("当前文档不是演示文稿。", nameof(session));
        return session.ApplyCommands(new ApplyRequest(deck.Id, snapshot.Revision, Guid.NewGuid(), "powerpoint.custom-shows",
            [new SetPresentationCustomShows(shows, defaultShowId)]));
    }

    /// <summary>Returns the playable entries of the specified or default show in order, including repeated slides.</summary>
    public static ImmutableArray<Guid> GetSlideShowOrder(WorksSession session, Guid? customShowId = null, long? revision = null) =>
        SlideShowOrder(GetDocument(session, revision), customShowId);

    internal static ImmutableArray<Guid> SlideShowOrder(PresentationDocument deck, Guid? customShowId)
    {
        var visible = deck.Slides.Where(slide => !slide.Hidden).Select(slide => slide.Id).ToImmutableArray();
        var selected = customShowId ?? deck.DefaultCustomShowId;
        if (selected is null) return visible;
        var show = deck.CustomShows.FirstOrDefault(item => item.Id == selected) ??
            throw new ArgumentException("该自定义放映已移除。", nameof(customShowId));
        var visibleIds = visible.ToHashSet();
        return [.. show.SlideIds.Where(visibleIds.Contains)];
    }
}
