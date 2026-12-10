using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record PngReplay(PngRenderEnvironment Environment, string Sha256)
{
    internal bool Matches(PngRenderEnvironment environment, string? digest) =>
        string.Equals(Sha256, digest, StringComparison.OrdinalIgnoreCase) && Environment.Matches(environment);
}

internal sealed partial class ConversionQueue
{
    private static void AddPngWorkerArguments(ProcessStartInfo start, PngPageOptions options, DateTimeOffset effectiveTime)
    {
        start.ArgumentList.Add("--report-environment");
        start.ArgumentList.Add("--page");
        start.ArgumentList.Add(options.PageNumber.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--dpi");
        start.ArgumentList.Add(options.Dpi.ToString("R", CultureInfo.InvariantCulture));
        if (options.Clip is { } clip)
        {
            start.ArgumentList.Add("--crop");
            start.ArgumentList.Add(FormattableString.Invariant($"{clip.X:R},{clip.Y:R},{clip.Width:R},{clip.Height:R}"));
        }
        start.ArgumentList.Add("--background");
        start.ArgumentList.Add(options.Background.ToString().ToLowerInvariant());
        start.ArgumentList.Add("--at");
        start.ArgumentList.Add(effectiveTime.ToString("O", CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--culture");
        start.ArgumentList.Add(options.CultureName ?? CultureInfo.InvariantCulture.Name);
    }

    private static PngPageReceipt ReadPngWorkerReceipt(JsonElement report, PngPageOptions expected, Stream png)
    {
        if (report.ValueKind != JsonValueKind.Object || !report.TryGetProperty("image", out var image) ||
            image.ValueKind != JsonValueKind.Object || !image.TryGetProperty("revision", out _) ||
            !image.TryGetProperty("background", out _) || !image.TryGetProperty("region", out var region) ||
            region.ValueKind != JsonValueKind.Object || !region.TryGetProperty("x", out _) ||
            !region.TryGetProperty("y", out _) || !image.TryGetProperty("colorSpace", out var colorSpace) ||
            colorSpace.ValueKind != JsonValueKind.String || !colorSpace.ValueEquals("sRGB"u8))
            throw new JsonException("PNG 工作进程报告缺少图像信息。");

        var receipt = image.Deserialize(WorkerJson.Default.PngPageReceipt)
            ?? throw new JsonException("PNG 工作进程未返回图像信息。");
        RemotePngReceipt.Validate(expected, receipt);
        ValidatePngEncoding(png, receipt);
        return receipt;
    }

    private static PngRenderEnvironment ReadPngEnvironment(JsonElement report, PngPageOptions expected,
        DateTimeOffset effectiveTime, PngPageReceipt receipt)
    {
        if (!report.TryGetProperty("environment", out var value) || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("fontManifestComplete", out var complete) ||
            complete.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new JsonException("PNG 工作进程报告缺少渲染环境。");
        var environment = value.Deserialize(WorkerJson.Default.PngRenderEnvironment)
            ?? throw new JsonException("PNG 工作进程未返回渲染环境。");
        RemotePngReceipt.ValidateEnvironment(expected, effectiveTime, environment, receipt);
        return environment;
    }

    private static void ValidatePngEncoding(Stream png, PngPageReceipt receipt)
    {
        // The page writer emits the signature, IHDR, sRGB and pHYs before IDAT.
        Span<byte> prefix = stackalloc byte[75];
        Span<byte> end = stackalloc byte[12];
        long size = png.Length;
        long maximumFirstDataLength = size - prefix.Length - 4 - end.Length;
        if (maximumFirstDataLength < 1)
            throw new InvalidDataException("PNG 制品不完整。");

        long position = png.Position;
        try
        {
            png.Position = 0;
            png.ReadExactly(prefix);
            var header = prefix[8..33];
            var color = prefix[33..46];
            var density = prefix[46..67];
            var firstData = prefix[67..];
            int pixelsPerMeter = (int)Math.Round(receipt.Dpi / 0.0254);
            int dataLength = BinaryPrimitives.ReadInt32BigEndian(firstData);
            if (!prefix[..8].SequenceEqual<byte>([137, 80, 78, 71, 13, 10, 26, 10]) ||
                BinaryPrimitives.ReadInt32BigEndian(header) != 13 || !header[4..8].SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadInt32BigEndian(header[8..]) != receipt.PixelWidth ||
                BinaryPrimitives.ReadInt32BigEndian(header[12..]) != receipt.PixelHeight ||
                !header[16..21].SequenceEqual<byte>([8, 6, 0, 0, 0]) ||
                BinaryPrimitives.ReadInt32BigEndian(color) != 1 || !color[4..8].SequenceEqual("sRGB"u8) || color[8] != 0 ||
                BinaryPrimitives.ReadInt32BigEndian(density) != 9 || !density[4..8].SequenceEqual("pHYs"u8) ||
                BinaryPrimitives.ReadInt32BigEndian(density[8..]) != pixelsPerMeter ||
                BinaryPrimitives.ReadInt32BigEndian(density[12..]) != pixelsPerMeter || density[16] != 1 ||
                dataLength < 1 || dataLength > maximumFirstDataLength || !firstData[4..].SequenceEqual("IDAT"u8))
                throw new InvalidDataException("PNG 制品与工作进程报告不一致。");

            png.Position = size - end.Length;
            png.ReadExactly(end);
            if (!end[..8].SequenceEqual("\0\0\0\0IEND"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(end[8..]) != 0xae426082u)
                throw new InvalidDataException("PNG 制品缺少有效的结束块。");
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("PNG 制品不完整。", error);
        }
        finally
        {
            png.Position = position;
        }
    }
}
