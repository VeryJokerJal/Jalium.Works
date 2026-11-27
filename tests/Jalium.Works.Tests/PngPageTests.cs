using System.Buffers.Binary;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;

namespace Jalium.Works.Tests;

public sealed class PngPageTests
{
    [Fact]
    public async Task CropInAPinnedRevisionMatchesTheSamePixelsAcrossBands()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new LogicalBounds(724, 35, 131, 222),
            Fill: "#357E93", Stroke: "#153541", Rotation: 14);
        var first = new Slide(Guid.NewGuid(), "#FFF0BB", []);
        var hidden = new Slide(Guid.NewGuid(), "#274A24", [], Hidden: true);
        var second = new Slide(Guid.NewGuid(), "#96B3C1", [shape]);
        var deck = new PresentationDocument(Guid.NewGuid(), [first, hidden, second], 930, 300);
        await using var session = PowerPointSdk.FromDocument(deck);
        session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "tester",
            [new SetSlides([first, hidden, second with { Background = "#8F4C29" }])]));

        using var full = new MemoryStream();
        var options = new PngPageOptions(2, 144, Background: PngBackground.Transparent);
        await session.RenderPagePngAsync(full, options, revision: 0);
        var crop = new LogicalBounds(713, 38, 158, 228);
        using var clipped = new AsyncOnlyOutput();
        var receipt = await session.RenderPagePngAsync(clipped, options with { Clip = crop }, revision: 0);
        Assert.Equal(new PngPageReceipt(0, 2, 144, 316, 456, crop, PngBackground.Transparent), receipt);
        using var source = SKBitmap.Decode(full.ToArray());
        byte[] clipBytes = clipped.ToArray();
        using var decoded = SKBitmap.Decode(clipBytes);
        Assert.Equal(0, source.GetPixel(0, 0).Alpha);
        Assert.Equal(new SKColor(0x35, 0x7E, 0x93), decoded.GetPixel(100, 200));
        for (int y = 0; y < decoded.Height; y++)
            Assert.True(decoded.GetPixelSpan(0, y)[..(decoded.Width * 4)].SequenceEqual(
                source.GetPixelSpan(1426, 76 + y)[..(decoded.Width * 4)]), $"Pixel band differs at cropped row {y}.");

        var metadata = ReadPngMetadata(clipBytes);
        Assert.True(metadata.Srgb);
        Assert.Equal(5669, metadata.PixelsPerMeter);

        using var old = new MemoryStream();
        using var updated = new MemoryStream();
        await session.RenderPagePngAsync(old, options with { Background = PngBackground.Document }, revision: 0);
        var current = await session.RenderPagePngAsync(updated, options with { Background = PngBackground.Document });
        using var oldBitmap = SKBitmap.Decode(old.ToArray());
        using var updatedBitmap = SKBitmap.Decode(updated.ToArray());
        Assert.Equal(1, current.Revision);
        Assert.Equal(new SKColor(0x96, 0xB3, 0xC1), oldBitmap.GetPixel(0, 0));
        Assert.Equal(new SKColor(0x8F, 0x4C, 0x29), updatedBitmap.GetPixel(0, 0));
    }

    [Fact]
    public async Task RefusesInvalidRegionsAndKeepsAnExistingFileWhenEncodingFails()
    {
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#E0E5F3", [])], 14_000, 14_000);
        await using var session = PowerPointSdk.FromDocument(deck);
        using var output = new MemoryStream();
        var budget = await Assert.ThrowsAsync<WorksSdkException>(() => session.RenderPagePngAsync(output, new PngPageOptions(Dpi: 600)));
        Assert.Equal("RESOURCE_LIMIT", budget.Diagnostic.Code);
        Assert.Equal(0, output.Length);

        var invalid = new PngPageOptions(Clip: new LogicalBounds(0, 13_999, 20, 5));
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => session.RenderPagePngAsync(output, invalid));
        Assert.Equal("INVALID_ARGUMENT", error.Diagnostic.Code);
        Assert.Equal(0, output.Length);

        var exact = await session.RenderPagePngAsync(output, new PngPageOptions(Dpi: 600, Clip: new LogicalBounds(0, 0, 960, 24)));
        Assert.Equal(8000, exact.PixelWidth);
        Assert.Equal(200, exact.PixelHeight);

        string file = Path.Combine(Path.GetTempPath(), $"works-png-{Guid.NewGuid():N}.png");
        await File.WriteAllTextAsync(file, "existing");
        try
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => DocumentOutput.ExportPagePngAsync(
                session.GetSnapshot(), file, new PngPageOptions(PageNumber: 2, Clip: new LogicalBounds(0, 0, 48, 48)), overwrite: true));
            Assert.Equal("existing", await File.ReadAllTextAsync(file));

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                DocumentOutput.ExportPagePngAsync(session.GetSnapshot(), file, new PngPageOptions(), true, cancellation.Token));
            Assert.Equal("existing", await File.ReadAllTextAsync(file));
        }
        finally { File.Delete(file); }
    }

    private static (bool Srgb, int PixelsPerMeter) ReadPngMetadata(ReadOnlySpan<byte> bytes)
    {
        bool srgb = false;
        int density = 0;
        for (int offset = 8; offset < bytes.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes[offset..]);
            var tag = bytes.Slice(offset + 4, 4);
            if (tag.SequenceEqual("sRGB"u8))
                srgb = bytes[offset + 8] == 0;
            if (tag.SequenceEqual("pHYs"u8))
                density = BinaryPrimitives.ReadInt32BigEndian(bytes[(offset + 8)..]);
            offset += length + 12;
        }
        return (srgb, density);
    }

    private sealed class AsyncOnlyOutput : Stream
    {
        private readonly MemoryStream _content = new();
        public byte[] ToArray() => _content.ToArray();
        public override bool CanWrite => true;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _content.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _content.Dispose();
            base.Dispose(disposing);
        }
    }
}
