using System.Collections.Concurrent;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

internal static class WorksheetDataBarBrushes
{
    private static readonly ConcurrentDictionary<(string Color, bool FromRight), Brush> Gradients = new();

    internal static Brush Fill(WorksheetDataBar bar, Brush solid)
    {
        if (!bar.Gradient || solid is not SolidColorBrush color) return solid;
        var key = (bar.Color, bar.OriginAtEnd);
        if (Gradients.TryGetValue(key, out var existing)) return existing;
        var rgb = color.Color;
        double origin = bar.OriginAtEnd ? 1 : 0;
        var brush = new LinearGradientBrush(rgb, Color.FromArgb(WorksheetDataBar.GradientEndOpacity, rgb.R, rgb.G, rgb.B),
            new Point(origin, .5), new Point(1 - origin, .5));
        if (brush.CanFreeze) brush.Freeze();
        return Gradients.Count < 512 ? Gradients.GetOrAdd(key, brush) : brush;
    }
}
