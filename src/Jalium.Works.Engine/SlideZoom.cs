using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideZoomTargetKind { Slide, Section }

/// <summary>The stable target and playback settings of an interactive slide thumbnail.</summary>
public sealed record SlideZoom(SlideZoomTargetKind TargetKind, Guid TargetId, bool ReturnToParent = true, uint? TransitionMilliseconds = null,
    bool ShowBackground = true, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CustomCover = false)
{
    internal bool IsValid => Enum.IsDefined(TargetKind) && TargetId != Guid.Empty;
}

internal static class PresentationZooms
{
    internal static ImmutableArray<Guid> Members(PresentationDocument deck, SlideZoom zoom) => zoom.TargetKind switch
    {
        SlideZoomTargetKind.Slide when deck.Slides.Any(slide => slide.Id == zoom.TargetId) => [zoom.TargetId],
        SlideZoomTargetKind.Section => deck.Sections.FirstOrDefault(section => section.Id == zoom.TargetId)?.SlideIds ?? [],
        _ => []
    };

    internal static IEnumerable<Guid> VisibleMembers(PresentationDocument deck, SlideZoom zoom)
    {
        var members = Members(deck, zoom);
        if (zoom.TargetKind == SlideZoomTargetKind.Slide) return members;
        var visible = deck.Slides.Where(slide => !slide.Hidden).Select(slide => slide.Id).ToHashSet();
        return members.Where(visible.Contains);
    }

    internal static Dictionary<Guid, Guid> SectionStarts(PresentationDocument deck)
    {
        var starts = new Dictionary<Guid, Guid>();
        if (deck.Sections.IsEmpty) return starts;
        var visible = deck.Slides.Where(slide => !slide.Hidden).Select(slide => slide.Id).ToHashSet();
        foreach (var section in deck.Sections)
        {
            var first = section.SlideIds.FirstOrDefault(visible.Contains);
            if (first != Guid.Empty) starts.Add(section.Id, first);
        }
        return starts;
    }

    internal static SlideAction? LinkFallback(SlideAction? action, IReadOnlyDictionary<Guid, Guid> sectionStarts)
    {
        if (action?.Zoom is not { } zoom) return action;
        var first = zoom.TargetKind == SlideZoomTargetKind.Slide ? zoom.TargetId : sectionStarts.GetValueOrDefault(zoom.TargetId);
        return first == Guid.Empty ? null : new(SlideActionKind.Slide, first, ScreenTip: action.ScreenTip);
    }

    internal static bool IsPreview(SlideObject item) => item.Kind == SlideObjectKind.Image &&
        (item.Visual?.Kind == SlideVisualKind.Svg || item.AssetId is not null && item.Visual is null);

    internal static bool IsSummaryItem(SlideObject item) =>
        item.ClickAction?.Zoom?.TargetKind == SlideZoomTargetKind.Section && IsPreview(item);

    internal static void Validate(PresentationDocument deck)
    {
        var slides = deck.Slides.Select(slide => slide.Id).ToHashSet();
        var sections = deck.Sections.Select(section => section.Id).ToHashSet();
        foreach (var item in deck.Slides.SelectMany(slide => SlideObjectTree.All(slide.Objects)))
        {
            if (item.ClickAction?.Zoom is { } zoom &&
                (!IsPreview(item) ||
                    !(zoom.TargetKind == SlideZoomTargetKind.Slide ? slides.Contains(zoom.TargetId) : sections.Contains(zoom.TargetId))))
                throw new InvalidDataException("缩放导航需要有效的缩略图和目标幻灯片或节。");
            if (item.IsZoomSummary && (item.Group is not { } group || group.Children.IsEmpty || !group.Children.All(IsSummaryItem)))
                throw new InvalidDataException("摘要缩放需要至少一个节缩放对象。");
        }
    }

    internal static PresentationDocument AfterStructureEdit(PresentationDocument before, PresentationDocument after)
    {
        if (before.Slides == after.Slides && before.Sections == after.Sections) return after;
        var slideIds = after.Slides.Select(slide => slide.Id).ToHashSet();
        var removedSlides = before.Slides.Where(slide => !slideIds.Contains(slide.Id)).Select(slide => slide.Id).ToHashSet();
        var sectionIds = after.Sections.Select(section => section.Id).ToHashSet();
        var removedSections = before.Sections.Where(section => !sectionIds.Contains(section.Id)).Select(section => section.Id).ToHashSet();
        if (removedSlides.Count == 0 && removedSections.Count == 0) return after;

        bool TargetRemoved(SlideZoom zoom) => zoom.TargetKind == SlideZoomTargetKind.Slide
            ? removedSlides.Contains(zoom.TargetId) : removedSections.Contains(zoom.TargetId);

        ImmutableArray<Slide>.Builder? revised = null;
        for (int i = 0; i < after.Slides.Length; i++)
        {
            var slide = after.Slides[i];
            var objects = SlideObjectTree.Map(slide.Objects, item =>
            {
                if (item.ClickAction?.Zoom is { } zoom && TargetRemoved(zoom))
                    return item with { ClickAction = null };
                if (item.IsZoomSummary && item.Group is { } group && group.Children.Any(child =>
                    child.ClickAction?.Zoom is { } target && TargetRemoved(target)))
                    return item with { IsZoomSummary = false };
                return item;
            });
            if (objects != slide.Objects)
                (revised ??= after.Slides.ToBuilder())[i] = slide with { Objects = objects };
        }
        return revised is null ? after : after with { Slides = revised.MoveToImmutable() };
    }
}
