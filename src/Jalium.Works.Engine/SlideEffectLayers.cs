using System.Globalization;

namespace Jalium.Works.Engine;

/// <summary>A flat vector pass in slide points. The caller applies the shape's transform to both frame and clip.</summary>
internal readonly record struct SlideEffectLayer(LogicalBounds Bounds, uint Color, LogicalBounds? Clip = null);

public sealed partial record SlideShapeEffects
{
    // Use identical contours and ARGB coverage on the Jalium stage, the PDF path writer and the PNG rasterizer.
    // These passes are display-only. The OOXML writer always uses Elements(), never these polygons.
    internal IEnumerable<SlideEffectLayer> Layers(SlideObject item)
    {
        if (!SupportsSilhouette(item) || item.Bounds is not { Width: > 0, Height: > 0 } frame) yield break;
        double limit = Math.Min(frame.Width, frame.Height) * .49;
        if (Reflection is { Opacity: > 0 } mirror)
        {
            var reflected = frame with { Y = frame.Y + frame.Height + mirror.Distance };
            double height = frame.Height * mirror.Extent;
            int strips = Math.Clamp((int)Math.Ceiling(height), 6, 48);
            uint color = Rgb(item.Fill!);
            // Nested clips share one edge. Adjacent strips would double-paint or miss a row at
            // fractional zoom, leaving visible stripes in the overview and exported thumbnails.
            double alpha = 0;
            for (int i = strips; i > 0 && alpha < 1; i--)
            {
                var desired = mirror.Opacity * (1 - (i - .5) / strips);
                uint rgba = Argb(color, (desired - alpha) / (1 - alpha));
                int increment = (byte)(rgba >> 24);
                if (increment == 0) continue;
                var clip = new LogicalBounds(frame.X, reflected.Y, frame.Width, height * i / strips);
                yield return new(reflected, rgba, clip);
                alpha += (1 - alpha) * increment / 255;
            }
        }

        if (Shadow is { Opacity: > 0 } shade)
        {
            double angle = (shade.Direction - (shade.RotateWithShape ? 0 : item.Rotation)) * (Math.PI / 180);
            var shifted = frame with
            {
                X = frame.X + Math.Cos(angle) * shade.Distance,
                Y = frame.Y + Math.Sin(angle) * shade.Distance
            };
            foreach (var layer in Ramp(shifted, Rgb(shade.Color), shade.Opacity, shade.Blur, -Math.Min(limit, shade.Blur)))
                yield return layer;
        }
        if (Glow is { Opacity: > 0 } light)
            foreach (var layer in Ramp(frame, Rgb(light.Color), light.Opacity, light.Radius, 0)) yield return layer;

        if (Depth is { } depth)
        {
            uint color = Argb(Rgb(depth.Color), 1);
            var distance = depth.Height / Math.Sqrt(2);
            int steps = Math.Clamp((int)Math.Ceiling(distance * 2), 1, 48);
            for (int i = steps; i > 0; --i)
            {
                double delta = distance * i / steps;
                yield return new(frame with { X = frame.X + delta, Y = frame.Y + delta }, color);
            }
        }
        if (SoftEdge is { } feather)
            foreach (var layer in Ramp(frame, Rgb(item.Fill!), 1, 0, -Math.Min(limit, feather))) yield return layer;
    }

    // Back-to-front nested silhouettes approximate a smooth coverage profile. Derive each layer's
    // incremental opacity from the composited alpha, including the rounding of the previous byte.
    private static IEnumerable<SlideEffectLayer> Ramp(LogicalBounds frame, uint color, double opacity, double outer, double inner)
    {
        int steps = outer == inner ? 1 : Math.Clamp((int)Math.Ceiling((outer - inner) * 1.5), 6, 32);
        double alpha = 0;
        for (int step = 0; step < steps && alpha < 1; step++)
        {
            double t = (step + 1d) / steps;
            double desired = opacity * t * t * (3 - 2 * t);
            uint layer = Argb(color, (desired - alpha) / (1 - alpha));
            int increment = (byte)(layer >> 24);
            if (increment == 0) continue;
            double pad = outer + (inner - outer) * ((step + .5) / steps);
            yield return new(new(frame.X - pad, frame.Y - pad, frame.Width + pad * 2, frame.Height + pad * 2), layer);
            alpha += (1 - alpha) * increment / 255;
        }
    }

    private static uint Rgb(string color) =>
        uint.Parse(color.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

    private static uint Argb(uint color, double opacity) =>
        (uint)Math.Round(Math.Clamp(opacity, 0, 1) * 255) << 24 | color;
}
