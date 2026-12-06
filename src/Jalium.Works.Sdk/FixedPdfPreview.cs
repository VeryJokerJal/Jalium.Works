namespace Jalium.Works.Sdk;

/// <summary>Sizes the visible PDF paper before asking a platform renderer for pixels.</summary>
internal readonly record struct FixedPdfPreview(double Zoom, double FitWidth = 0, double FitHeight = 0)
{
    internal const double MinimumFitZoom = .05;
    internal const double MaximumFitZoom = 8;

    internal Display Measure(double nativeWidth, double nativeHeight)
    {
        double standard = Math.Min(1, 840 / Math.Max(1, nativeWidth));
        double width = nativeWidth * standard;
        double height = nativeHeight * standard;
        double zoom = Zoom;
        if (FitWidth > 0)
        {
            double fit = FitWidth / width;
            if (FitHeight > 0) fit = Math.Min(fit, FitHeight / height);
            zoom = Math.Clamp(fit, MinimumFitZoom, MaximumFitZoom);
        }
        return new(width * zoom, height * zoom, zoom);
    }

    internal readonly record struct Display(double Width, double Height, double Zoom)
    {
        internal (int Width, int Height) RasterSize()
        {
            double scale = Math.Min(Math.Clamp(Width * 1.5, 380, 2800) / Width, 4000 / Math.Max(Width, Height));
            return (Math.Max(1, (int)(Width * scale)), Math.Max(1, (int)(Height * scale)));
        }
    }
}
