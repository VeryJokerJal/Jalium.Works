using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;

namespace Jalium.Works.Tests;

public sealed class PresentationPageCacheTests
{
    [Fact]
    public async Task LayoutAndPngReuseUnchangedScenesAcrossEditsAndReordering()
    {
        var first = TextSlide("First slide");
        var second = TextSlide("Second slide");
        var third = TextSlide("Third slide");
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, second, third], 400, 160));
        var initial = await session.LayoutAsync();
        Assert.Equal(3, initial.Pages.Length);
        var statistics = PowerPointSdk.GetPageRenderStatistics(session);
        Assert.Equal(3L, statistics.RecordedPages);
        Assert.Equal(0L, statistics.ReusedPages);

        var edited = first with { Objects = [first.Objects[0] with { Text = "Edited slide" }] };
        var restyled = third with { Background = "#FFEBA0", Notes = "Speaker notes" };
        session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "editor",
            [new SetSlides([restyled, second with { Hidden = true }, edited])]));

        var current = await session.LayoutAsync();
        Assert.Equal(2, current.Pages.Length);
        Assert.Contains("Third", string.Join(" ", current.Pages[0].Content.Select(item => item.Label)));
        Assert.Contains("Edited", string.Join(" ", current.Pages[1].Content.Select(item => item.Label)));
        statistics = PowerPointSdk.GetPageRenderStatistics(session);
        Assert.Equal(4L, statistics.RecordedPages);
        Assert.Equal(1L, statistics.ReusedPages);

        var options = new PngPageOptions(Dpi: 72, Clip: new LogicalBounds(6, 8, 200, 115));
        using var actual = new MemoryStream();
        using var expected = new MemoryStream();
        await session.RenderPagePngAsync(actual, options);
        await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), expected, options);
        Assert.Equal(expected.ToArray(), actual.ToArray());
        using var bitmap = SKBitmap.Decode(actual.ToArray());
        Assert.Equal(new SKColor(0xFF, 0xEB, 0xA0), bitmap.GetPixel(0, 0));
        statistics = PowerPointSdk.GetPageRenderStatistics(session);
        Assert.Equal(4L, statistics.RecordedPages);
        Assert.Equal(2L, statistics.ReusedPages);
    }

    [Fact]
    public async Task AReplacingSceneKeepsTheOldRevisionAliveDuringPngStreaming()
    {
        var first = TextSlide("Original slide");
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first], 400, 160));
        var original = session.GetSnapshot();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var output = new ReentrantPngStream(async token =>
        {
            var edited = first with { Objects = [first.Objects[0] with { Text = "Replacing slide" }] };
            session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "editor", [new SetSlides([edited])]));
            var layout = await session.LayoutAsync(cancellationToken: token);
            Assert.Contains("Replacing", string.Join(" ", layout.Pages[0].Content.Select(item => item.Label)));
        });
        using var expected = new MemoryStream();
        var options = new PngPageOptions(Dpi: 72);
        var receipt = await session.RenderPagePngAsync(output, options, revision: 0, cancellationToken: timeout.Token);
        await DocumentOutput.RenderPagePngAsync(original, expected, options, timeout.Token);

        Assert.True(output.Reentered);
        Assert.Equal(0, receipt.Revision);
        var statistics = PowerPointSdk.GetPageRenderStatistics(session);
        Assert.Equal(2L, statistics.RecordedPages);
        Assert.Equal(1, statistics.RetainedPages);
        Assert.Equal(expected.ToArray(), output.ToArray());
    }

    private static Slide TextSlide(string text) => new(Guid.NewGuid(), "#FFFFFF",
        [new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new LogicalBounds(35, 34, 300, 60), Text: text)]);

    private sealed class ReentrantPngStream(Func<CancellationToken, Task> renderLatest) : MemoryStream
    {
        internal bool Reentered { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!Reentered && buffer.Length == 8 && buffer.Span[4..].SequenceEqual("IDAT"u8))
            {
                Reentered = true;
                await renderLatest(cancellationToken);
            }
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
