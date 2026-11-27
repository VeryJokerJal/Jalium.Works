using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideVisualKind { Svg, Model3D }

/// <summary>An embedded slide source. PNG and JPEG previews use the existing raster asset table.</summary>
public sealed record SlideVisualAsset(Guid Id, SlideVisualKind Kind,
    [property: JsonConverter(typeof(RasterBytesConverter))] ImmutableArray<byte> Bytes)
{
    public const int MaximumSvgBytes = 512 * 1024;
    public const int MaximumModelBytes = 16 * 1024 * 1024;
    internal const long MaximumTotalBytes = 48 * 1024 * 1024;

    public static SlideVisualAsset ReadSvg(ReadOnlySpan<byte> content) => Read(SlideVisualKind.Svg, content);
    public static SlideVisualAsset ReadGlb(ReadOnlySpan<byte> content) => Read(SlideVisualKind.Model3D, content);
    public static Task<SlideVisualAsset> OpenSvgAsync(string path, CancellationToken token = default) => OpenAsync(path, SlideVisualKind.Svg, token);
    public static Task<SlideVisualAsset> OpenGlbAsync(string path, CancellationToken token = default) => OpenAsync(path, SlideVisualKind.Model3D, token);

    private static async Task<SlideVisualAsset> OpenAsync(string path, SlideVisualKind kind, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 32768,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        int limit = kind == SlideVisualKind.Svg ? MaximumSvgBytes : MaximumModelBytes;
        if (file.Length is <= 0 || file.Length > limit) throw new InvalidDataException("图形资源超出文件预算。");
        var bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (file.ReadByte() != -1) throw new InvalidDataException("图形资源在读取期间发生变化。");
        return Read(kind, bytes);
    }

    private static SlideVisualAsset Read(SlideVisualKind kind, ReadOnlySpan<byte> content)
    {
        ValidateContent(kind, content);
        return new(Identity(kind, content), kind, ImmutableArray.Create(content.ToArray()));
    }

    internal static void ValidateAssets(ImmutableDictionary<Guid, SlideVisualAsset> assets)
    {
        long size = 0;
        foreach (var (id, asset) in assets)
        {
            if (asset is null || asset.Id != id || (size += asset.Bytes.Length) > MaximumTotalBytes)
                throw new InvalidDataException("演示文件超出矢量或三维资源预算。");
            ValidateContent(asset.Kind, asset.Bytes.AsSpan());
            if (Identity(asset.Kind, asset.Bytes.AsSpan()) != id)
                throw new InvalidDataException("幻灯片资源标识无效。");
        }
    }

    private static Guid Identity(SlideVisualKind kind, ReadOnlySpan<byte> bytes) => StableIds.From(kind == SlideVisualKind.Svg ? "slide-svg" : "slide-glb",
        DocumentStore.Digest(bytes));

    private static void ValidateContent(SlideVisualKind kind, ReadOnlySpan<byte> data)
    {
        if (kind == SlideVisualKind.Svg)
        {
            _ = SlideSvgDrawing.Read(data);
            return;
        }
        if (kind != SlideVisualKind.Model3D || data.Length is < 20 or > MaximumModelBytes || !data.StartsWith("glTF"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != 2 || BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != data.Length)
            throw new InvalidDataException("需要完整的 glTF 2.0 二进制模型。");
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (length < 2 || length % 4 != 0 || length > data.Length - 20 || !data[16..].StartsWith("JSON"u8))
            throw new InvalidDataException("三维模型缺少结构描述。");
        int end = 20 + (int)length;
        if (end != data.Length && (data.Length - end < 8 || !data[(end + 4)..].StartsWith("BIN\0"u8) ||
            (data.Length - end) % 4 != 0 || BinaryPrimitives.ReadUInt32LittleEndian(data[end..]) != data.Length - end - 8))
            throw new InvalidDataException("三维模型二进制块无效。");
        try
        {
            var json = new Utf8JsonReader(data.Slice(20, (int)length), new JsonReaderOptions { MaxDepth = 48 });
            if (!json.Read() || json.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("三维模型描述无效。");
            while (json.Read())
                if (json.TokenType == JsonTokenType.PropertyName && json.ValueTextEquals("uri"u8))
                    throw new InvalidDataException("三维模型必须将所有依赖内嵌在 GLB 容器中。");
        }
        catch (JsonException error) { throw new InvalidDataException("三维模型描述无效。", error); }
    }
}

/// <summary>A source associated with an image shape. For a model, the native drawing descriptor retains its saved view.</summary>
public sealed record SlideVisual(SlideVisualKind Kind, Guid AssetId, string? ModelMarkup = null)
{
    internal void Validate(ImmutableDictionary<Guid, SlideVisualAsset> assets)
    {
        if (!assets.TryGetValue(AssetId, out var asset) || asset.Kind != Kind || Kind == SlideVisualKind.Svg && ModelMarkup is not null)
            throw new InvalidDataException("缺少匹配的幻灯片图形资源。");
        if (ModelMarkup is not null) _ = OpenXmlFormat.ReadProtectedModelMarkup(ModelMarkup);
    }
}
