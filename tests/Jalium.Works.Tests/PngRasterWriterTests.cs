using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class PngRasterWriterTests
{
    [Fact]
    public async Task AwaitsGuardedTilesInBandOrderBeforeReadingTheirPixels()
    {
        var region = new LogicalBounds(1534, 62, 7, 5);
        var receipt = PngPageWriter.Prepare(2, new PngPageOptions(Dpi: 72, Clip: region), 1600, 120);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<PngRasterTile>();
        using var output = new MemoryStream();
        var writing = PngPageWriter.WriteRasterAsync(output, receipt, async (tile, pixels, token) =>
        {
            requests.Add(tile);
            if (requests.Count == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            Assert.Equal(tile.Width * tile.Height * 4, pixels.Length);
            Assert.Equal(0, pixels.Span[3]);
            token.ThrowIfCancellationRequested();
            FillTile(tile, pixels.Span);
        }, default);

        try
        {
            var first = await Task.WhenAny(entered.Task, writing);
            if (first == writing) await writing;
            Assert.Same(entered.Task, first);
            Assert.Single(requests);
            Assert.False(writing.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await writing;

        PngRasterTile[] expected =
        [
            new(-2, -2, 72, 1540, 68), new(1534, -2, 72, 1540, 68),
            new(-2, 62, 72, 1540, 68), new(1534, 62, 72, 1540, 68)
        ];
        Assert.Equal(expected, requests);
        var decoded = RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        Assert.Equal((7, 5), (decoded.Width, decoded.Height));
        for (int y = 0; y < decoded.Height; y++)
        for (int x = 0; x < decoded.Width; x++)
        {
            int offset = (y * decoded.Width + x) * 4;
            var pixel = decoded.Pixels.AsSpan(offset, 4);
            Assert.Equal((byte)((1534 + x + 7 * (62 + y)) & 255), pixel[0]);
            Assert.Equal((byte)(62 + y), pixel[1]);
            Assert.Equal((byte)((1534 + x) & 255), pixel[2]);
            Assert.Equal(255, pixel[3]);
        }
    }

    [Theory]
    [InlineData(-0.25)]
    [InlineData(double.NaN)]
    [InlineData(2147483547d)]
    public async Task InvalidRasterOriginNeverWritesToTheCallerStream(double origin)
    {
        var receipt = new PngPageReceipt(0, 1, 72, 4, 4, new LogicalBounds(origin, 0, 4, 4),
            PngBackground.Transparent);
        using var output = new MemoryStream();
        byte[] original = "caller-owned bytes"u8.ToArray();
        output.Write(original);
        output.Position = 2;
        int calls = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => PngPageWriter.WriteRasterAsync(output, receipt, (_, _, _) =>
        {
            calls++;
            return ValueTask.CompletedTask;
        }, default));
        Assert.Equal(0, calls);
        Assert.Equal(2, output.Position);
        Assert.Equal(original, output.ToArray());
    }

    private static void FillTile(PngRasterTile tile, Span<byte> pixels)
    {
        for (int row = 0; row < tile.Height; row++)
        for (int column = 0; column < tile.Width; column++)
        {
            int x = (int)tile.Left + column, y = (int)tile.Top + row;
            int offset = (row * tile.Width + column) * 4;
            pixels[offset] = (byte)((x + 7 * y) & 255);
            pixels[offset + 1] = (byte)(y & 255);
            pixels[offset + 2] = (byte)(x & 255);
            pixels[offset + 3] = 255;
        }
    }
}
