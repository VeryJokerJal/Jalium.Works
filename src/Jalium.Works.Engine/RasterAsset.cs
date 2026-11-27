using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum RasterFormat { Png, Jpeg }

public sealed record ImageCrop(double Left, double Top, double Right, double Bottom)
{
    [JsonIgnore]
    public bool IsValid => Within(Left) && Within(Right) && Within(Top) && Within(Bottom)
        && Left + Right < 1 && Top + Bottom < 1;
    private static bool Within(double value) => double.IsFinite(value) && value is >= 0 and < 1;
}

public sealed record RasterAsset(Guid Id, RasterFormat Format, int PixelWidth, int PixelHeight,
    [property: JsonConverter(typeof(RasterBytesConverter))] ImmutableArray<byte> Bytes)
{
    internal const int MaximumImageBytes = 16 * 1024 * 1024;
    internal const int MaximumPixelCount = 20_000_000;
    internal const long MaximumTotalBytes = 64L * 1024 * 1024;

    public static RasterAsset Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumImageBytes)
            throw new InvalidDataException("图片超过 16 MB 的文件预算。");
        var (format, width, height) = Header(bytes);
        if (width <= 0 || height <= 0 || (long)width * height > MaximumPixelCount)
            throw new InvalidDataException("图片尺寸超出 2,000 万像素的预算。");
        string digest = DocumentStore.Digest(bytes);
        return new RasterAsset(StableIds.From("raster", digest), format, width, height, ImmutableArray.Create(bytes.ToArray()));
    }

    public static async Task<RasterAsset> OpenAsync(string path, CancellationToken token = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > MaximumImageBytes)
            throw new InvalidDataException("图片超过 16 MB 的文件预算。");
        var content = GC.AllocateUninitializedArray<byte>((int)file.Length);
        await file.ReadExactlyAsync(content, token).ConfigureAwait(false);
        if (file.ReadByte() != -1)
            throw new InvalidDataException("图片在打开过程中发生变化。");
        return Read(content);
    }

    internal void Validate()
    {
        if (Bytes.IsDefaultOrEmpty || Bytes.Length > MaximumImageBytes)
            throw new InvalidDataException("图片资产超出文件预算。");
        var (format, width, height) = Header(Bytes.AsSpan());
        if (Id != StableIds.From("raster", DocumentStore.Digest(Bytes.AsSpan())) || format != Format || width != PixelWidth ||
            height != PixelHeight || width <= 0 || height <= 0 || (long)width * height > MaximumPixelCount)
            throw new InvalidDataException("图片资产标识或尺寸无效。");
    }

    private static (RasterFormat Format, int Width, int Height) Header(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 33 && data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            && BinaryPrimitives.ReadUInt32BigEndian(data[8..]) == 13 && data[12..16].SequenceEqual("IHDR"u8))
            return (RasterFormat.Png, BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));
        if (data.Length >= 4 && data[0] == 0xff && data[1] == 0xd8)
        {
            int offset = 2;
            while (offset + 8 < data.Length && data[offset++] == 0xff)
            {
                while (offset < data.Length && data[offset] == 0xff) offset++;
                if (offset + 2 >= data.Length)
                    break;
                byte marker = data[offset++];
                if (marker is 0xda or 0xd9)
                    break;
                if (marker is >= 0xd0 and <= 0xd7 or 0x01)
                    continue;
                int length = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
                if (length < 2 || offset + length > data.Length)
                    break;
                if (length >= 8 && marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
                    return (RasterFormat.Jpeg, BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 5)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 3)..]));
                offset += length;
            }
        }
        throw new NotSupportedException("支持可识别的 PNG 或 JPEG 图片。");
    }
}

public sealed class RasterBytesConverter : JsonConverter<ImmutableArray<byte>>
{
    public override ImmutableArray<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.ValueSpan.Length > (RasterAsset.MaximumImageBytes + 2) / 3 * 4 || !reader.TryGetBytesFromBase64(out var bytes))
            throw new JsonException("图片数据编码无效或超出预算。");
        return ImmutableArray.Create(bytes);
    }

    public override void Write(Utf8JsonWriter writer, ImmutableArray<byte> value, JsonSerializerOptions options)
        => writer.WriteBase64StringValue(value.AsSpan());
}
