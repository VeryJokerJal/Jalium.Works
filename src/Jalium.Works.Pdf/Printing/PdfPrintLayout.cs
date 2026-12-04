using System.Runtime.InteropServices;

namespace Jalium.Works.Pdf;

// The PDF renderer measures pages in 96-DPI DIPs. A printer uses physical device dots.
internal readonly record struct PdfPrintSize(double Width, double Height);

internal readonly record struct PrinterPageMetrics(int PrintableWidth, int PrintableHeight,
    int PhysicalWidth, int PhysicalHeight, int LeftInset, int TopInset, int DpiX, int DpiY)
{
    internal PrinterPagePlacement Place(PdfPrintSize page)
    {
        if (PrintableWidth <= 0 || PrintableHeight <= 0 || DpiX <= 0 || DpiY <= 0 ||
            !(page.Width > 0 && page.Height > 0 && double.IsFinite(page.Width) && double.IsFinite(page.Height)))
            throw new InvalidDataException("打印机或 PDF 页面返回了无效的纸张尺寸。");

        double width = page.Width * DpiX / 96;
        double height = page.Height * DpiY / 96;
        // Driver-reported media dimensions are rounded to whole device dots.
        bool samePaper = PhysicalWidth > 0 && PhysicalHeight > 0 && LeftInset >= 0 && TopInset >= 0 &&
            Math.Abs(width - PhysicalWidth) <= DpiX * .75 / 25.4 &&
            Math.Abs(height - PhysicalHeight) <= DpiY * .75 / 25.4;
        if (samePaper)
        {
            // The driver will clip marks in its hardware margins. Preserve the PDF's physical coordinates.
            return new(Round((PhysicalWidth - width) / 2 - LeftInset), Round((PhysicalHeight - height) / 2 - TopInset),
                Math.Max(1, Round(width)), Math.Max(1, Round(height)));
        }

        double fit = Math.Min(PrintableWidth / width, PrintableHeight / height);
        int w = Math.Clamp(Round(width * fit), 1, PrintableWidth);
        int h = Math.Clamp(Round(height * fit), 1, PrintableHeight);
        return new((PrintableWidth - w) / 2, (PrintableHeight - h) / 2, w, h);
    }

    internal (int Width, int Height) RasterSize(PrinterPagePlacement placement, bool highQuality)
    {
        const int maximumEdge = 12_000;
        const int maximumPixels = 24_000_000;
        int dpi = Math.Min(highQuality ? 600 : 150, Math.Max(DpiX, DpiY));
        double width = placement.Width * (double)dpi / DpiX;
        double height = placement.Height * (double)dpi / DpiY;
        double reductions = Math.Min(maximumEdge / Math.Max(width, height), Math.Sqrt(maximumPixels / (width * height)));
        double scale = Math.Min(1, reductions);
        return (Math.Max(1, (int)Math.Floor(width * scale)), Math.Max(1, (int)Math.Floor(height * scale)));
    }

    private static int Round(double value) => checked((int)Math.Round(value, MidpointRounding.AwayFromZero));
}

internal readonly record struct PrinterPagePlacement(int X, int Y, int Width, int Height);

[StructLayout(LayoutKind.Sequential)]
internal readonly struct PrinterPageRange(uint first, uint last)
{
    internal readonly uint First = first;
    internal readonly uint Last = last;
}

internal static class PdfPrintPages
{
    internal static IEnumerable<int> Select(int count, int current, bool currentOnly, ReadOnlySpan<PrinterPageRange> ranges)
    {
        if (count <= 0 || (uint)current >= count)
            throw new ArgumentOutOfRangeException(nameof(count), "没有可打印的 PDF 页面。");
        if (currentOnly) return [current];
        if (ranges.IsEmpty) return Enumerable.Range(0, count);
        var selected = new SortedSet<int>();
        foreach (var range in ranges)
        {
            if (range.First < 1 || range.Last < range.First || range.Last > count)
                throw new InvalidDataException("系统打印对话框返回了无效的页范围。");
            for (int page = (int)range.First - 1; page < range.Last; page++) selected.Add(page);
        }
        return selected;
    }
}
