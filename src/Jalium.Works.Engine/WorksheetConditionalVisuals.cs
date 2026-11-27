using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorksheetThresholdKind { Minimum, Maximum, Number, Percent, Percentile }
public readonly record struct WorksheetConditionalThreshold(WorksheetThresholdKind Kind, double Value = 0, bool Inclusive = true);
public readonly record struct WorksheetColorStop(WorksheetConditionalThreshold Threshold, string Color);
public sealed record ColorScaleCondition(ImmutableArray<WorksheetColorStop> Stops) : WorksheetCondition;
public sealed record DataBarCondition(WorksheetConditionalThreshold Minimum, WorksheetConditionalThreshold Maximum,
    string Color, int MinimumLength = 10, int MaximumLength = 90, bool ShowValue = true) : WorksheetCondition;
public enum WorksheetIconSet { Arrows, TrafficLights, Symbols }
public sealed record IconSetCondition(WorksheetIconSet Set, ImmutableArray<WorksheetConditionalThreshold> Thresholds,
    bool Reverse = false, bool ShowValue = true) : WorksheetCondition;

/// <summary>Horizontal bar and optional zero axis as normalized coordinates within the cell.</summary>
public sealed record WorksheetDataBar(double Start, double End, double? Axis, string Color, bool ShowValue);
/// <summary>An icon in the low, middle or high band of the configured set.</summary>
public sealed record WorksheetCellIcon(WorksheetIconSet Set, int Level, bool ShowValue)
{
    public string Color => Level switch { 0 => "#B73D41", 1 => "#946314", _ => "#226D51" };
    public string Glyph => Set switch
    {
        WorksheetIconSet.Arrows => Level switch { 0 => "↓", 1 => "→", _ => "↑" },
        WorksheetIconSet.Symbols => Level switch { 0 => "×", 1 => "!", _ => "✓" },
        _ => Level switch { 0 => "●", 1 => "◐", _ => "○" }
    };
}

public readonly record struct WorksheetCellAppearance(CellStyle? Style, WorksheetDataBar? DataBar, WorksheetCellIcon? Icon)
{
    public bool ShowValue => DataBar?.ShowValue != false && Icon?.ShowValue != false;
}
