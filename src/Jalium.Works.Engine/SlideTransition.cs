using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideTransitionKind { Cut, Fade, FadeThroughBlack, Push, Wipe, Morph }
public enum SlideTransitionDirection { Left, Right, Up, Down }
public enum SlideMorphDetail { Objects, Words, Characters }

/// <summary>Effect on entering a slide and the conditions for leaving it. Times use milliseconds.</summary>
public sealed record SlideTransition(SlideTransitionKind Kind = SlideTransitionKind.Cut, uint DurationMilliseconds = 0,
    SlideTransitionDirection Direction = SlideTransitionDirection.Left, bool AdvanceOnClick = true, uint? AdvanceAfterMilliseconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] SlideMorphDetail MorphDetail = SlideMorphDetail.Objects)
{
    public const uint MaximumAdvanceMilliseconds = int.MaxValue;

    internal void Validate()
    {
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Direction) || !Enum.IsDefined(MorphDetail) ||
            Kind != SlideTransitionKind.Morph && MorphDetail != SlideMorphDetail.Objects || AdvanceAfterMilliseconds > MaximumAdvanceMilliseconds ||
            (Kind is not (SlideTransitionKind.Push or SlideTransitionKind.Wipe) && Direction != SlideTransitionDirection.Left))
            throw new InvalidDataException("幻灯片切换效果或方向无效。");
    }
}

internal static class SlideMorphKeys
{
    internal const int MaximumLength = 180;
    internal static bool IsValid(string key) => key.Length is > 0 and <= MaximumLength && !string.IsNullOrWhiteSpace(key) &&
        !key.StartsWith("!!", StringComparison.Ordinal) && !key.Any(char.IsControl);
}
