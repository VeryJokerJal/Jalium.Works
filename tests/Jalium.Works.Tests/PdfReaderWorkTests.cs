using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class PdfReaderWorkTests
{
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
