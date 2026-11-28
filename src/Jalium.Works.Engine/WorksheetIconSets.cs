using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorksheetIconSet
{
    Arrows, TrafficLights, Symbols,
    GrayArrows, Flags, FramedTrafficLights, Signs, PlainSymbols,
    FourArrows, FourGrayArrows, RedToBlack, FourRatings, FourTrafficLights,
    FiveArrows, FiveGrayArrows, FiveRatings, Quarters, Stars, Triangles, Boxes
}

/// <summary>Identifies an icon by its set and its zero-based level, ordered from low to high.</summary>
public readonly record struct WorksheetIconReference(WorksheetIconSet Set, int Index);

public static class WorksheetIconSets
{
    private readonly record struct Entry(WorksheetIconSet Set, string Token, int Count, bool Extended = false);

    private static readonly Entry[] Entries =
    [
        new(WorksheetIconSet.Arrows, "3Arrows", 3),
        new(WorksheetIconSet.TrafficLights, "3TrafficLights1", 3),
        new(WorksheetIconSet.Symbols, "3Symbols", 3),
        new(WorksheetIconSet.GrayArrows, "3ArrowsGray", 3),
        new(WorksheetIconSet.Flags, "3Flags", 3),
        new(WorksheetIconSet.FramedTrafficLights, "3TrafficLights2", 3),
        new(WorksheetIconSet.Signs, "3Signs", 3),
        new(WorksheetIconSet.PlainSymbols, "3Symbols2", 3),
        new(WorksheetIconSet.FourArrows, "4Arrows", 4),
        new(WorksheetIconSet.FourGrayArrows, "4ArrowsGray", 4),
        new(WorksheetIconSet.RedToBlack, "4RedToBlack", 4),
        new(WorksheetIconSet.FourRatings, "4Rating", 4),
        new(WorksheetIconSet.FourTrafficLights, "4TrafficLights", 4),
        new(WorksheetIconSet.FiveArrows, "5Arrows", 5),
        new(WorksheetIconSet.FiveGrayArrows, "5ArrowsGray", 5),
        new(WorksheetIconSet.FiveRatings, "5Rating", 5),
        new(WorksheetIconSet.Quarters, "5Quarters", 5),
        new(WorksheetIconSet.Stars, "3Stars", 3, Extended: true),
        new(WorksheetIconSet.Triangles, "3Triangles", 3, Extended: true),
        new(WorksheetIconSet.Boxes, "5Boxes", 5, Extended: true)
    ];

    private static readonly IReadOnlyDictionary<WorksheetIconSet, Entry> BySet = Entries.ToDictionary(item => item.Set);
    private static readonly IReadOnlyDictionary<string, WorksheetIconSet> ByToken = Entries.ToDictionary(item => item.Token, item => item.Set, StringComparer.Ordinal);

    public static ImmutableArray<WorksheetIconSet> All { get; } = [.. Entries.Select(item => item.Set)];

    public static int LevelCount(WorksheetIconSet set) => Lookup(set).Count;

    /// <summary>Creates the evenly spaced percent boundaries used for a new icon rule.</summary>
    public static ImmutableArray<WorksheetConditionalThreshold> DefaultThresholds(WorksheetIconSet set)
    {
        int count = LevelCount(set);
        return [.. Enumerable.Range(0, count)
            .Select(index => new WorksheetConditionalThreshold(WorksheetThresholdKind.Percent, Math.Round(index * 100d / count)))];
    }

    internal static bool Contains(WorksheetIconReference icon) =>
        BySet.TryGetValue(icon.Set, out var entry) && icon.Index >= 0 && icon.Index < entry.Count;
    internal static bool IsExtended(WorksheetIconSet set) => Lookup(set).Extended;
    internal static string Token(WorksheetIconSet set) => Lookup(set).Token;

    internal static WorksheetIconSet? Read(string? token) =>
        token is not null && ByToken.TryGetValue(token, out var set) ? set : null;

    private static Entry Lookup(WorksheetIconSet set) => BySet.TryGetValue(set, out var entry)
        ? entry : throw new ArgumentOutOfRangeException(nameof(set));
}
