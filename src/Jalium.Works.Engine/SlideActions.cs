using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideActionKind { Slide, External, Next, Previous, First, Last, LastViewed, EndShow, CustomShow, Zoom }

/// <summary>Click action associated with the whole object. A slide link uses a stable slide identity.</summary>
public sealed record SlideAction(SlideActionKind Kind, Guid? TargetSlideId = null, string? Address = null, string? ScreenTip = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TargetCustomShowId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReturnToCaller { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideZoom? Zoom { get; init; }

    /// <summary>Checks whether the address may be opened by an interactive host.</summary>
    public bool TryBrowserTarget(out Uri? target)
    {
        target = null;
        return Kind == SlideActionKind.External && IsValid && Address is { } address && TextNavigation.TryBrowserAddress(address, out target);
    }

    internal bool IsValid => Enum.IsDefined(Kind) && (ScreenTip is null ||
        ScreenTip.Length <= 255 && !ScreenTip.Any(char.IsControl)) &&
        (Kind == SlideActionKind.CustomShow || TargetCustomShowId is null && !ReturnToCaller) &&
        (Kind == SlideActionKind.Zoom || Zoom is null) && (Kind switch
    {
        SlideActionKind.Slide => TargetSlideId is { } target && target != Guid.Empty && Address is null,
        SlideActionKind.CustomShow => TargetSlideId is null && Address is null && TargetCustomShowId is { } show && show != Guid.Empty,
        SlideActionKind.Zoom => TargetSlideId is null && Address is null && Zoom is { IsValid: true },
        SlideActionKind.External => TargetSlideId is null && Address is { } address && TextNavigation.ValidTarget(TextLinkKind.External, address, null, ScreenTip),
        _ => TargetSlideId is null && Address is null
    });

    internal static ImmutableArray<Slide> RemoveDeletedTargets(ImmutableArray<Slide> incoming, ImmutableArray<Slide> previous)
    {
        if (incoming.IsDefaultOrEmpty || incoming.Any(slide => slide is null || slide.Objects.IsDefault)) return incoming;
        var remaining = incoming.Select(slide => slide.Id).ToHashSet();
        var deleted = previous.Where(slide => !remaining.Contains(slide.Id)).Select(slide => slide.Id).ToHashSet();
        if (deleted.Count == 0) return incoming;
        var slides = incoming.ToBuilder();
        for (int i = 0; i < incoming.Length; i++)
        {
            var slide = incoming[i];
            var objects = SlideObjectTree.Map(slide.Objects, item =>
                item.ClickAction is { TargetSlideId: { } target, Kind: SlideActionKind.Slide } && deleted.Contains(target)
                    ? item with { ClickAction = null } : item);
            if (objects != slide.Objects) slides[i] = slide with { Objects = objects };
        }
        return slides.MoveToImmutable();
    }
}
