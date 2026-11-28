using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorksheetThresholdKind { Minimum, Maximum, Number, Percent, Percentile }
public readonly record struct WorksheetConditionalThreshold(WorksheetThresholdKind Kind, double Value = 0, bool Inclusive = true);
public readonly record struct WorksheetColorStop(WorksheetConditionalThreshold Threshold, string Color);
public sealed record ColorScaleCondition(ImmutableArray<WorksheetColorStop> Stops) : WorksheetCondition;
public sealed record DataBarCondition(WorksheetConditionalThreshold Minimum, WorksheetConditionalThreshold Maximum,
    string Color, int MinimumLength = 10, int MaximumLength = 90, bool ShowValue = true) : WorksheetCondition;
public sealed record IconSetCondition(WorksheetIconSet Set, ImmutableArray<WorksheetConditionalThreshold> Thresholds,
    bool Reverse = false, bool ShowValue = true) : WorksheetCondition
{
    /// <summary>Explicit low-to-high icon assignments. An empty array uses the set; a null entry hides that band.</summary>
    public ImmutableArray<WorksheetIconReference?> CustomIcons { get; init; } = [];
    internal bool NeedsExtendedXlsx => WorksheetIconSets.IsExtended(Set) || !CustomIcons.IsEmpty;

    public WorksheetIconReference? IconForBand(int band)
    {
        int count = WorksheetIconSets.LevelCount(Set);
        ArgumentOutOfRangeException.ThrowIfNegative(band);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(band, count);
        return CustomIcons.IsDefaultOrEmpty ? new(Set, Reverse ? count - 1 - band : band) : CustomIcons[band];
    }
}

/// <summary>Horizontal bar and optional zero axis as normalized coordinates within the cell.</summary>
public sealed record WorksheetDataBar(double Start, double End, double? Axis, string Color, bool ShowValue);
/// <summary>The actual icon displayed in a cell after evaluating its band and any custom assignment.</summary>
public sealed record WorksheetCellIcon(WorksheetIconSet Set, int Level, bool ShowValue)
{
    public string Color => WorksheetIconArtwork.Color(new(Set, Level));
    public string Glyph => WorksheetIconArtwork.Glyph(new(Set, Level));
}

public readonly record struct WorksheetCellAppearance(CellStyle? Style, WorksheetDataBar? DataBar, WorksheetCellIcon? Icon)
{
    internal bool SuppressIconValue { get; init; }
    public bool ShowValue => !SuppressIconValue && DataBar?.ShowValue != false && Icon?.ShowValue != false;
}
