using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public enum PngBackground { Document, White, Transparent }

public sealed record PngPageOptions(int PageNumber = 1, double Dpi = 144, LogicalBounds? Clip = null,
    PngBackground Background = PngBackground.Document, DateTimeOffset? CalculationTime = null)
{
    public WorksheetPrintSource? WorksheetSource { get; init; }
    public string? CultureName { get; init; }
}

public sealed record PngPageReceipt(long Revision, int PageNumber, double Dpi, int PixelWidth, int PixelHeight,
    LogicalBounds Region, PngBackground Background)
{
    public string ColorSpace => "sRGB";
}

// A guarded rectangle in visible page points, with a row-major straight RGBA destination.
internal readonly record struct PngRasterTile(double Left, double Top, double Dpi, int Width, int Height);

internal static partial class PngPageWriter
{
    private const int MaximumEdge = 32_768;
    private const long MaximumPixels = 160_000_000;
    private const int TileWidth = 1536;
    private const int TileHeight = 64;
    private const int Guard = 2;
    private const int GuardedTileWidth = TileWidth + Guard * 2;
    private const int GuardedTileHeight = TileHeight + Guard * 2;
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly byte[] HeaderTag = "IHDR"u8.ToArray();
    private static readonly byte[] ColorTag = "sRGB"u8.ToArray();
    private static readonly byte[] DensityTag = "pHYs"u8.ToArray();
    private static readonly byte[] DataTag = "IDAT"u8.ToArray();
    private static readonly byte[] EndTag = "IEND"u8.ToArray();
    private static readonly uint[] CrcTable = CreateCrcTable();

    internal static void ValidateOptions(PngPageOptions options)
    {
        if (options.PageNumber is < 1 or > 1_000)
            throw new ArgumentOutOfRangeException(nameof(options), "页码必须在 1 到 1,000 之间。");
        if (!double.IsFinite(options.Dpi) || options.Dpi is < 36 or > 600 || !Enum.IsDefined(options.Background))
            throw new ArgumentException("PNG 分辨率必须在 36 到 600 DPI 之间，并选择受支持的背景。", nameof(options));
    }

    internal static PngPageReceipt Prepare(long revision, PngPageOptions options, double pageWidth, double pageHeight)
    {
        var region = options.Clip ?? new LogicalBounds(0, 0, pageWidth, pageHeight);
        if (!(region.X >= 0 && region.Y >= 0 && region.Width > 0 && region.Height > 0 &&
            region.X + region.Width <= pageWidth + 0.000001 && region.Y + region.Height <= pageHeight + 0.000001))
            throw new ArgumentException("裁剪区域必须完整位于所选页面内。", nameof(options));

        double width = Math.Max(1, Math.Ceiling(DevicePixels(region.Width, options.Dpi)));
        double height = Math.Max(1, Math.Ceiling(DevicePixels(region.Height, options.Dpi)));
        if (width > MaximumEdge || height > MaximumEdge || width * height > MaximumPixels)
            throw new InvalidDataException("PNG 超出单边 32,768 像素或总计 1.6 亿像素的输出预算。");
        return new PngPageReceipt(revision, options.PageNumber, options.Dpi, (int)width, (int)height, region, options.Background);
    }

    private static double DevicePixels(double points, double dpi)
    {
        double pixels = points * dpi / 72;
        double nearest = Math.Round(pixels);
        // A pixel-aligned region written in points can round a few ulps away from its exact pixel.
        double tolerance = 4 * (Math.BitIncrement(pixels) - pixels);
        return Math.Abs(pixels - nearest) <= tolerance ? nearest : pixels;
    }

    internal static byte[] EncodeRgba(int width, int height, ReadOnlySpan<byte> pixels)
    {
        int rowBytes = checked(width * 4);
        if (width < 1 || height < 1 || pixels.Length != checked(rowBytes * height))
            throw new ArgumentException("PNG 像素数据与图像尺寸不一致。", nameof(pixels));
        using var output = new MemoryStream();
        output.Write(Signature);
        WriteChunkAsync(output, HeaderTag, Header(width, height), default).GetAwaiter().GetResult();
        WriteChunkAsync(output, ColorTag, new byte[] { 0 }, default).GetAwaiter().GetResult();
        using var chunks = new ImageDataStream(output, default);
        using (var compressed = new ZLibStream(chunks, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] row = new byte[rowBytes + 1];
            for (int y = 0; y < height; y++)
            {
                pixels.Slice(y * rowBytes, rowBytes).CopyTo(row.AsSpan(1));
                compressed.Write(row);
            }
        }
        WriteChunkAsync(output, EndTag, ReadOnlyMemory<byte>.Empty, default).GetAwaiter().GetResult();
        return output.ToArray();
    }

    internal static void ValidateRasterGrid(PngPageReceipt receipt, double minimumDpi = 36)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.PixelWidth is < 1 or > MaximumEdge || receipt.PixelHeight is < 1 or > MaximumEdge ||
            (long)receipt.PixelWidth * receipt.PixelHeight > MaximumPixels)
            throw new InvalidDataException("PNG 超出单边 32,768 像素或总计 1.6 亿像素的输出预算。");
        if (!double.IsFinite(receipt.Dpi) || receipt.Dpi < minimumDpi || receipt.Dpi > 600)
            throw new ArgumentException("页面渲染分辨率超出支持范围。", nameof(receipt));

        ValidateAxis(DevicePixels(receipt.Region.X, receipt.Dpi), receipt.PixelWidth, TileWidth);
        ValidateAxis(DevicePixels(receipt.Region.Y, receipt.Dpi), receipt.PixelHeight, TileHeight);

        static void ValidateAxis(double origin, int length, int tileSize)
        {
            if (!double.IsFinite(origin) || origin < 0 || origin > int.MaxValue)
                throw new InvalidDataException("PNG 裁剪位置超出图块坐标范围。");
            long end = (long)Math.Floor(origin) + length;
            long guardedEnd = ((end - 1) / tileSize + 1) * tileSize + Guard;
            if (guardedEnd > int.MaxValue)
                throw new InvalidDataException("PNG 裁剪位置超出图块坐标范围。");
        }
    }

    // The buffer is cleared and reused. The renderer can hold it until its ValueTask completes.
    internal static Task WriteRasterAsync(Stream output, PngPageReceipt receipt,
        Func<PngRasterTile, Memory<byte>, CancellationToken, ValueTask> render, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(render);
        byte[]? tilePixels = null;
        return WriteTilesAsync(output, receipt, async (tile, band, cancellation) =>
        {
            byte[] pixels = tilePixels ??= new byte[GuardedTileWidth * GuardedTileHeight * 4];
            pixels.AsSpan().Clear();
            double pointsPerPixel = 72 / receipt.Dpi;
            var geometry = new PngRasterTile((tile.OriginX + tile.PhaseX) * pointsPerPixel,
                (tile.OriginY + tile.PhaseY) * pointsPerPixel, receipt.Dpi, GuardedTileWidth, GuardedTileHeight);
            await render(geometry, pixels, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            CopyTileRows(tile, pixels, band.Span);
        }, token);
    }

    private static async Task WriteTilesAsync(Stream output, PngPageReceipt receipt,
        Func<PngTile, Memory<byte>, CancellationToken, ValueTask> draw, CancellationToken token, IncrementalHash? pixelHash = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException("输出流需要可写。", nameof(output));
        ValidateRasterGrid(receipt);
        int width = receipt.PixelWidth, height = receipt.PixelHeight;
        int rowBytes = checked(width * 4);
        byte[] row = new byte[rowBytes + 1];
        byte[] band = new byte[rowBytes * Math.Min(height, TileHeight)];

        var density = new byte[9];
        int pixelsPerMeter = (int)Math.Round(receipt.Dpi / 0.0254);
        BinaryPrimitives.WriteInt32BigEndian(density, pixelsPerMeter);
        BinaryPrimitives.WriteInt32BigEndian(density.AsSpan(4), pixelsPerMeter);
        density[8] = 1;

        await output.WriteAsync(Signature, token).ConfigureAwait(false);
        await WriteChunkAsync(output, HeaderTag, Header(width, height), token).ConfigureAwait(false);
        await WriteChunkAsync(output, ColorTag, new byte[] { 0 }, token).ConfigureAwait(false);
        await WriteChunkAsync(output, DensityTag, density, token).ConfigureAwait(false);
        using var chunks = new ImageDataStream(output, token);
        await using (var compressed = new ZLibStream(chunks, CompressionLevel.Fastest, leaveOpen: true))
        {
            foreach (var tile in Tiles(receipt))
            {
                token.ThrowIfCancellationRequested();
                await draw(tile, band, token).ConfigureAwait(false);
                if (tile.BandOffset + tile.RowBytes != rowBytes) continue;
                for (int y = 0; y < tile.Rows; y++)
                {
                    band.AsSpan(y * rowBytes, rowBytes).CopyTo(row.AsSpan(1));
                    pixelHash?.AppendData(row, 1, rowBytes);
                    await compressed.WriteAsync(row, token).ConfigureAwait(false);
                }
            }
        }
        await WriteChunkAsync(output, EndTag, ReadOnlyMemory<byte>.Empty, token).ConfigureAwait(false);
    }

    // The fixed page-space grid keeps pixel-aligned regions identical to the corresponding full page.
    private static IEnumerable<PngTile> Tiles(PngPageReceipt receipt)
    {
        double left = DevicePixels(receipt.Region.X, receipt.Dpi), top = DevicePixels(receipt.Region.Y, receipt.Dpi);
        int originX = (int)Math.Floor(left), originY = (int)Math.Floor(top);
        int endX = originX + receipt.PixelWidth, endY = originY + receipt.PixelHeight;
        double phaseX = left - originX, phaseY = top - originY;
        int stride = receipt.PixelWidth * 4;
        for (int tileY = originY / TileHeight * TileHeight; tileY < endY; tileY += TileHeight)
        {
            int firstY = Math.Max(originY, tileY);
            int rows = Math.Min(endY, tileY + TileHeight) - firstY;
            for (int tileX = originX / TileWidth * TileWidth; tileX < endX; tileX += TileWidth)
            {
                int firstX = Math.Max(originX, tileX);
                yield return new(tileX - Guard, tileY - Guard, phaseX, phaseY,
                    firstX - tileX + Guard, firstY - tileY + Guard, (Math.Min(endX, tileX + TileWidth) - firstX) * 4,
                    rows, (firstX - originX) * 4, stride, firstY - originY);
            }
        }
    }

    private readonly record struct PngTile(int OriginX, int OriginY, double PhaseX, double PhaseY,
        int SourceX, int SourceY, int RowBytes, int Rows, int BandOffset, int BandStride, int OutputY);

    private static byte[] Header(int width, int height)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 6;
        return header;
    }

    private static async ValueTask WriteChunkAsync(Stream output, ReadOnlyMemory<byte> tag, ReadOnlyMemory<byte> data,
        CancellationToken token)
    {
        byte[] prefix = new byte[8], suffix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, data.Length);
        tag.CopyTo(prefix.AsMemory(4));
        uint crc = UpdateCrc(UpdateCrc(uint.MaxValue, tag.Span), data.Span);
        BinaryPrimitives.WriteUInt32BigEndian(suffix, ~crc);
        await output.WriteAsync(prefix, token).ConfigureAwait(false);
        await output.WriteAsync(data, token).ConfigureAwait(false);
        await output.WriteAsync(suffix, token).ConfigureAwait(false);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
            crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ value)];
        return crc;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint crc = index;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0);
            table[index] = crc;
        }
        return table;
    }

    private sealed class ImageDataStream(Stream output, CancellationToken token) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            buffer.IsEmpty ? ValueTask.CompletedTask
                : WriteChunkAsync(output, DataTag, buffer, cancellationToken.CanBeCanceled ? cancellationToken : token);
    }
}
