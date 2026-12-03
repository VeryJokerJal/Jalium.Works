using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor : IWorksPresenceSurface
{
    public RemotePresenceLocation? CapturePresenceLocation() => CurrentSlide is { Hidden: false } slide
        ? new RemoteSlidePresence(slide.Id, [.. _selection.Order().Take(24)]) : null;

    public void ShowPresencePeers(IReadOnlyList<RemotePresenceParticipant> peers) => _stage?.SetPresencePeers(peers);

    public string? DescribePresenceLocation(RemotePresenceLocation location)
    {
        if (location is not RemoteSlidePresence slide || PresenceSlideIndex(slide.SlideId) is not { } index) return null;
        return slide.ObjectIds.IsDefaultOrEmpty ? $"第 {index + 1} 张幻灯片" : $"第 {index + 1} 张幻灯片 · {slide.ObjectIds.Length} 个对象";
    }

    public bool LocatePresence(RemotePresenceLocation location)
    {
        if (location is not RemoteSlidePresence slide || PresenceSlideIndex(slide.SlideId) is not { } index) return false;
        Select(index);
        return _index == index;
    }

    private int? PresenceSlideIndex(Guid id)
    {
        if (_document is not { } document) return null;
        for (int index = 0; index < document.Slides.Length; index++)
            if (document.Slides[index].Id == id && !document.Slides[index].Hidden) return index;
        return null;
    }
}
