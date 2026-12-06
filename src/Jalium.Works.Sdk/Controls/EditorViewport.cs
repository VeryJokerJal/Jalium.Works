using Jalium.UI.Controls;

namespace Jalium.Works.Sdk.UI;

/// <summary>Offsets in device-independent units at the captured editor zoom.</summary>
public readonly record struct EditorViewport(double HorizontalOffset, double VerticalOffset)
{
    internal static EditorViewport Capture(ScrollViewer? viewer) =>
        viewer is null ? default : new(ViewOffset(viewer.HorizontalOffset), ViewOffset(viewer.VerticalOffset));

    internal static bool CanApply(ScrollViewer? viewer) =>
        viewer is { ViewportWidth: > 0, ViewportHeight: > 0 };

    // Scale the paper-relative position. Offsets inside the fixed gutters stay in device-independent units.
    internal EditorViewport Rescale(double ratio, double leftInset, double topInset) =>
        new(ScaleOffset(HorizontalOffset, leftInset, ratio), ScaleOffset(VerticalOffset, topInset, ratio));

    private static double ScaleOffset(double offset, double inset, double ratio) =>
        offset <= inset ? offset : inset + (offset - inset) * ratio;

    internal void Apply(ScrollViewer viewer)
    {
        viewer.ScrollToHorizontalOffset(ViewOffset(HorizontalOffset));
        viewer.ScrollToVerticalOffset(ViewOffset(VerticalOffset));
    }

    private static double ViewOffset(double offset) => double.IsFinite(offset) ? Math.Max(0, offset) : 0;
}

/// <summary>A one-based fixed page and the offsets within its scrolling surface.</summary>
public readonly record struct FixedPageViewport(int PageNumber, EditorViewport Scroll);
