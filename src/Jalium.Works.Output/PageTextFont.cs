namespace Jalium.Works.Output;

internal readonly record struct PageTextMetrics(float Ascent, float Descent, float Leading);
internal readonly record struct PageTextInk(float Left, float Right);

// The line breaker works with the same metric and span types for both font sources.
internal abstract class PageTextFont
{
    internal virtual ManagedOpenTypeFont? Managed => null;
    internal abstract float Size { get; }
    internal abstract PageTextMetrics Metrics { get; }
    internal abstract float MeasureText(string text);
    internal abstract float MeasureText(string text, out PageTextInk ink);
}

internal sealed class ManagedPageTextFont(ManagedOpenTypeFont font) : PageTextFont
{
    internal override ManagedOpenTypeFont Managed { get; } = font;
    internal override float Size => Managed.Points;

    internal override PageTextMetrics Metrics
    {
        get
        {
            var metrics = Managed.Metrics;
            return new(metrics.Ascent, metrics.Descent, metrics.Leading);
        }
    }

    internal override float MeasureText(string text) =>
        Managed.TryMeasure(text, out float width) ? width : throw new ManagedWordFontUnavailableException();

    internal override float MeasureText(string text, out PageTextInk ink)
    {
        if (!Managed.TryMeasure(text, out float width, out var bounds)) throw new ManagedWordFontUnavailableException();
        ink = new(bounds.Left, bounds.Right);
        return width;
    }
}

// This signal discards an in-memory native attempt before any bytes are published.
internal sealed class ManagedWordFontUnavailableException : Exception;
