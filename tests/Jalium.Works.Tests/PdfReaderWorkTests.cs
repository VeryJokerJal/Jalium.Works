using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class PdfReaderWorkTests
{
    [Fact]
    public void FitUsesTheRendererVisibleDimensionsAfterPageRotationAndClipping()
    {
        var width = new FixedPdfPreview(1.5, FitWidth: 450).Measure(480, 720);
        Assert.Equal(.9375, width.Zoom, 9);
        Assert.Equal(450, width.Width, 9);
        Assert.Equal(675, width.Height, 9);

        var page = new FixedPdfPreview(1.5, FitWidth: 450, FitHeight: 300);
        var portrait = page.Measure(480, 720);
        var landscape = page.Measure(720, 480);
        Assert.Equal(200, portrait.Width, 9);
        Assert.Equal(300, portrait.Height, 9);
        Assert.Equal(450, landscape.Width, 9);
        Assert.Equal(300, landscape.Height, 9);
        Assert.NotEqual(portrait.Zoom, landscape.Zoom);

        var manual = new FixedPdfPreview(1.25).Measure(1200, 1800);
        Assert.Equal(1050, manual.Width, 9);
        Assert.Equal(1575, manual.Height, 9);
        Assert.Equal(1.25, manual.Zoom);
    }

    [Fact]
    public void FitHasFiniteLimitsAndPreviewRasterRespectsTheLongEdgeBudget()
    {
        var small = new FixedPdfPreview(1, FitWidth: 1, FitHeight: 1).Measure(640, 480);
        var large = new FixedPdfPreview(1, FitWidth: 100_000).Measure(640, 480);
        Assert.Equal(.05, small.Zoom);
        Assert.Equal(8, large.Zoom);

        var longPaper = new FixedPdfPreview(1, FitWidth: 410).Measure(120, 32_000);
        var raster = longPaper.RasterSize();
        Assert.Equal(410, longPaper.Width, 9);
        Assert.InRange(raster.Width, 1, 40);
        Assert.InRange(raster.Height, 3999, 4000);
        Assert.True((long)raster.Width * raster.Height <= 16_000_000);
    }

    [Fact]
    public void DarkReadingCompositesTransparentPaperAndKeepsColoredMarks()
    {
        byte[] original =
        [
            230, 40, 91, 0, 0, 0, 0, 128, 0, 0, 0, 255, 9, 9, 9, 9,
            31, 122, 236, 255, 255, 255, 255, 255, 90, 90, 90, 255, 8, 8, 8, 8
        ];
        byte[] before = original.ToArray();

        var tinted = ReadingPagePalette.Recolor(original, 3, 2, 16, redFirst: false, DocumentReadingTheme.Dark, default);

        Assert.Equal(before, original);
        Assert.Equal(24, tinted.Length);
        Assert.Equal(new byte[] { 27, 27, 27, 255, 132, 132, 132, 255, 236, 236, 236, 255 }, tinted[..12]);
        Assert.True(tinted[14] > tinted[13] && tinted[13] > tinted[12]);
        Assert.Equal(new byte[] { 27, 27, 27, 255 }, tinted[16..20]);
    }

    [Fact]
    public void HighContrastKeepsAntialiasingSamplesAndHonorsCancellation()
    {
        byte[] original = [15, 15, 15, 255, 140, 140, 140, 255, 245, 245, 245, 255];
        var contrasted = ReadingPagePalette.Recolor(original, 3, 1, 12, redFirst: true, DocumentReadingTheme.HighContrast, default);

        Assert.Equal(new byte[] { 0, 0, 0, 255, 127, 127, 127, 255, 255, 255, 255, 255 }, contrasted);
        Assert.Throws<OperationCanceledException>(() =>
            ReadingPagePalette.Recolor(original, 3, 1, 12, redFirst: true, DocumentReadingTheme.Dark, new CancellationToken(true)));
    }

    [Fact]
    public async Task SlowNativeFrameThatIgnoresCancellationCannotOverwriteTheLatestPage()
    {
        using var work = new LatestUiRequest();
        var firstFrame = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFrame = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int displayed = 0;
        using var first = work.Begin()!;
        Task firstPublish = Publish(first, firstFrame.Task);
        using var second = work.Begin()!;
        Task secondPublish = Publish(second, secondFrame.Task);

        Assert.True(first.Token.IsCancellationRequested);
        secondFrame.SetResult(2);
        await secondPublish;
        firstFrame.SetResult(1);
        await firstPublish;

        Assert.Equal(2, displayed);
        Assert.True(second.IsCurrent);

        async Task Publish(LatestUiRequest.Request request, Task<int> frame)
        {
            int page = await frame;
            if (request.IsCurrent) displayed = page;
        }
    }

    [Fact]
    public async Task ClosingInvalidatesPendingWorkButReleasesStreamOnlyAfterNativeOperationsDrain()
    {
        using var requests = new LatestUiRequest();
        var stream = new TrackedStream();
        using var owner = new PdfResourceLifetime(stream);
        using var print = owner.Retain();
        using var frame = requests.Begin()!;
        var nativeSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task rendering = Raster();

        requests.Dispose();
        owner.Dispose();

        Assert.True(frame.Token.IsCancellationRequested);
        Assert.False(frame.IsCurrent);
        Assert.Null(requests.Begin());
        Assert.Throws<ObjectDisposedException>(() => owner.Retain());
        Assert.Equal(0, stream.CloseCount);

        print.Dispose();
        Assert.Equal(0, stream.CloseCount);
        nativeSettled.SetResult();
        await rendering;
        Assert.Equal(1, stream.CloseCount);
        owner.Dispose();
        Assert.Equal(1, stream.CloseCount);

        async Task Raster()
        {
            using var lease = owner.Retain();
            await nativeSettled.Task;
            Assert.Equal(0, stream.CloseCount);
        }
    }

    [Fact]
    public void CompletingOldRequestDoesNotRevokeAnOpenForAnotherDocument()
    {
        using var work = new LatestUiRequest();
        using var first = work.Begin()!;
        work.Cancel();
        using var second = work.Begin()!;
        first.Dispose();

        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(first.IsCurrent);
        Assert.True(second.IsCurrent);
        Assert.False(second.Token.IsCancellationRequested);
    }

    private sealed class TrackedStream : IDisposable
    {
        public int CloseCount { get; private set; }
        public void Dispose() => CloseCount++;
    }
}
