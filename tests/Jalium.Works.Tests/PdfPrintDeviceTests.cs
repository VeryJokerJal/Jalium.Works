using Jalium.Works.Pdf;

namespace Jalium.Works.Tests;

public sealed class PdfPrintDeviceTests
{
    [Fact]
    public void MatchingMediaKeepsThePdfOriginAndMarginsInPhysicalCoordinates()
    {
        // A4 driver measurements at 600 DPI, with hardware margins around the imageable area.
        var printer = new PrinterPageMetrics(4761, 6746, 4961, 7016, 100, 120, 600, 600);
        var media = new PdfPrintSize(210 * 96 / 25.4, 297 * 96 / 25.4);
        var placement = printer.Place(media);

        Assert.Equal(new PrinterPagePlacement(-100, -120, 4961, 7016), placement);
        int userMargin = (int)Math.Round(15 * 600 / 25.4);
        Assert.Equal(254, placement.X + userMargin);
    }

    [Fact]
    public void DifferentMediaFitsTheImageableAreaAtTheOriginalAspectRatioEvenWithNonSquareDeviceDots()
    {
        var printer = new PrinterPageMetrics(2400, 6000, 2550, 6600, 75, 300, 300, 600);
        var landscape = new PdfPrintSize(1056, 816);
        var placement = printer.Place(landscape);

        Assert.Equal(new PrinterPagePlacement(0, 1145, 2400, 3709), placement);
        Assert.Equal(landscape.Width / landscape.Height,
            (placement.Width / (double)printer.DpiX) / (placement.Height / (double)printer.DpiY), 3);
    }

    [Fact]
    public void DriverDensityAndPdfPermissionsBoundThePrintRaster()
    {
        var printer = new PrinterPageMetrics(1200, 7200, 1260, 7420, 30, 110, 300, 900);
        var placement = new PrinterPagePlacement(0, 0, 1200, 7200);
        Assert.Equal((2400, 4800), printer.RasterSize(placement, highQuality: true));
        Assert.Equal((600, 1200), printer.RasterSize(placement, highQuality: false));

        var large = printer.RasterSize(new(0, 0, 50_000, 150_000), highQuality: true);
        Assert.InRange((long)large.Width * large.Height, 23_900_000, 24_000_000);
    }

    [Fact]
    public void ADriverRangePrintsEachRequestedLogicalPageOnceInPreviewOrder()
    {
        Assert.Equal(new[] { 0, 1, 2, 3 }, PdfPrintPages.Select(4, 2, false, []));
        Assert.Equal(new[] { 2 }, PdfPrintPages.Select(4, 2, true, []));
        Assert.Equal(new[] { 0, 1, 3, 4 }, PdfPrintPages.Select(6, 2, false, [new(4, 5), new(1, 2), new(5, 5)]));
        Assert.Throws<InvalidDataException>(() => PdfPrintPages.Select(4, 0, false, [new(2, 5)]));
        Assert.Throws<InvalidDataException>(() => PdfPrintPages.Select(4, 0, false, [new(3, 1)]));
    }
}
