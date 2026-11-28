using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorksheetThresholdKind { Minimum, Maximum, Number, Percent, Percentile, AutomaticMinimum, AutomaticMaximum, Formula }
public readonly record struct WorksheetConditionalThreshold(WorksheetThresholdKind Kind, double Value = 0, bool Inclusive = true)
{
    /// <summary>A numeric expression using absolute references, including the leading equals sign.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Formula { get; init; }
}
public readonly record struct WorksheetColorStop(WorksheetConditionalThreshold Threshold, string Color);
public sealed record ColorScaleCondition(ImmutableArray<WorksheetColorStop> Stops) : WorksheetCondition;
public sealed record DataBarCondition(WorksheetConditionalThreshold Minimum, WorksheetConditionalThreshold Maximum,
    string Color, int MinimumLength = 10, int MaximumLength = 90, bool ShowValue = true) : WorksheetCondition
{
    /// <summary>Extended appearance. A null value preserves the classic rule's appearance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetDataBarOptions? Options { get; init; }
}

public enum WorksheetDataBarDirection { Context, LeftToRight, RightToLeft }
public enum WorksheetDataBarAxisPosition { Automatic, Middle, None }

/// <summary>Colors use #RRGGBB. A null negative color shares the corresponding positive color.</summary>
public sealed record WorksheetDataBarOptions(
    bool Gradient = true,
    WorksheetDataBarDirection Direction = WorksheetDataBarDirection.Context,
    WorksheetDataBarAxisPosition AxisPosition = WorksheetDataBarAxisPosition.Automatic,
    string? NegativeFillColor = "#FF0000",
    string? BorderColor = null,
    string? NegativeBorderColor = null,
    string AxisColor = "#000000");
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
public sealed record WorksheetDataBar(double Start, double End, double? Axis, string Color, bool ShowValue)
{
    internal const byte GradientEndOpacity = 51;
    public string? BorderColor { get; init; }
    public string AxisColor { get; init; } = "#62726A";
    public bool Gradient { get; init; }
    /// <summary>The bar starts at its right edge and grows toward the left.</summary>
    public bool OriginAtEnd { get; init; }
}
/// <summary>The actual icon displayed in a cell after evaluating its band and any custom assignment.</summary>
public sealed record WorksheetCellIcon(WorksheetIconSet Set, int Level, bool ShowValue)
{
    public string Color => WorksheetIconArtwork.Color(new(Set, Level));
    public string Glyph => WorksheetIconArtwork.Glyph(new(Set, Level));
}

public readonly record struct WorksheetCellAppearance(CellStyle? Style, WorksheetDataBar? DataBar, WorksheetCellIcon? Icon)
{
    internal bool SuppressIconValue { get; init; }
    internal string? ConditionalColor { get; init; }
    public bool ShowValue => !SuppressIconValue && DataBar?.ShowValue != false && Icon?.ShowValue != false;
}
