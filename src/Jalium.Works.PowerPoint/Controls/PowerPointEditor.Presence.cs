using Jalium.Works.Engine;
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

    /// <summary>Select a visible search target without changing the slide or revealing hidden objects.</summary>
    public bool SelectSearchResult(RemoteSlidePresence result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (PresenceSlideIndex(result.SlideId) is not { } index || _document is null) return false;
        Guid? target = null;
        if (!result.ObjectIds.IsDefaultOrEmpty)
        {
            if (result.ObjectIds.Length != 1 || !_document.Slides[index].Objects.Any(item =>
                item.Id == result.ObjectIds[0] && !item.Hidden)) return false;
            target = result.ObjectIds[0];
        }
        if (!TryCommitPendingInput()) return false;
        Select(index);
        if (CurrentSlide?.Id != result.SlideId) return false;
        Picked(this, new SlidePick(target));
        return _picked == target;
    }

    /// <summary>Reveal a resolved review message, including replies on removed objects and slides.</summary>
    public bool SelectCommentSearchResult(RemoteSearchNavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        if (Session?.Snapshot is not { Document: PresentationDocument deck } snapshot ||
            navigation.ResolveComment(deck) is not { } hit || _commentsPane is null) return false;
        var thread = deck.CommentThreads.First(item => item.Id == hit.ThreadId);
        var anchor = PowerPointSdk.LocateComment(deck, thread.Anchor);
        Guid? root = null;
        if (anchor.SlideNumber is { } number)
        {
            var slide = deck.Slides[number - 1];
            if (slide.Hidden) return false;
            if (anchor.State == SlideCommentAnchorState.Object && anchor.ObjectId is { } id)
            {
                if (SlideObjectTree.Find(slide.Objects, id) is not { IsVisible: true }) return false;
                root = SlideObjectTree.RootOf(slide.Objects, id);
            }
        }
        var location = new SlideSearchLocation(anchor.SlideId, anchor.SlideNumber ?? 0, SlideTextStory.Comment, anchor.ObjectId, root)
        {
            Comment = new(hit.ThreadId, hit.MessageId, hit.ReplyTo, hit.Author, hit.Resolved, anchor.State)
        };
        return NavigateSearchMatch(new(location, navigation.Location.Start, hit.MatchedText, "", ""), snapshot.Revision);
    }

    public override bool LocateCompatibilityTarget(CompatibilityTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!TryCommitPendingInput() || _document?.Slides.FirstOrDefault(slide => slide.Id == target.ContainerId) is not { } slide)
            return false;
        if (target.ObjectId is { } id && SlideObjectTree.Find(slide.Objects, id) is not { IsVisible: true })
            return false;

        Select(slide.Id);
        if (CurrentSlide?.Id != target.ContainerId) return false;
        Picked(this, new SlidePick(target.ObjectId));
        return target.ObjectId is null || _picked == target.ObjectId ||
            _tools.Layout.FocusedLocation(slide)?.Source.Id == target.ObjectId;
    }

    private int? PresenceSlideIndex(Guid id)
    {
        if (_document is not { } document) return null;
        for (int index = 0; index < document.Slides.Length; index++)
            if (document.Slides[index].Id == id && !document.Slides[index].Hidden) return index;
        return null;
    }
}
