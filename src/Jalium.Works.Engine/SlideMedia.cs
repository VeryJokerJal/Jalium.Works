using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideMediaKind { Audio, Video }
public enum SlideMediaFormat { Wave, Mp3, Mp4, M4a }

/// <summary>A content-addressed local audio or video payload used by a presentation.</summary>
public sealed record SlideMediaAsset(Guid Id, SlideMediaFormat Format,
    [property: JsonConverter(typeof(SlideMediaBytesConverter))] ImmutableArray<byte> Bytes)
{
    public const int MaximumFileBytes = 24 * 1024 * 1024;
    internal const int MaximumDocumentBytes = 48 * 1024 * 1024;
    internal const int MaximumAssets = 128;

    [JsonIgnore]
    public SlideMediaKind Kind => Format == SlideMediaFormat.Mp4 ? SlideMediaKind.Video : SlideMediaKind.Audio;

    [JsonIgnore]
    public string Extension => Format switch
    {
        SlideMediaFormat.Wave => ".wav", SlideMediaFormat.Mp3 => ".mp3", SlideMediaFormat.M4a => ".m4a", _ => ".mp4"
    };

    internal string ContentType => Format switch
    {
        SlideMediaFormat.Wave => "audio/wav", SlideMediaFormat.Mp3 => "audio/mpeg",
        SlideMediaFormat.M4a => "audio/mp4", _ => "video/mp4"
    };

    public static SlideMediaAsset Read(ReadOnlySpan<byte> bytes, string fileName)
    {
        var format = Detect(bytes, fileName);
        return new(Identity(bytes, format), format, ImmutableCollectionsMarshal.AsImmutableArray(bytes.ToArray()));
    }

    internal static SlideMediaAsset Create(byte[] bytes, string fileName)
    {
        var format = Detect(bytes, fileName);
        return new(Identity(bytes, format), format, ImmutableCollectionsMarshal.AsImmutableArray(bytes));
    }

    public static async Task<SlideMediaAsset> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        string local = LocalPath(path);
        await using var input = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length is <= 0 or > MaximumFileBytes)
            throw new InvalidDataException("媒体文件大小必须在 1 B 至 24 MB 之间。");
        var data = GC.AllocateUninitializedArray<byte>((int)input.Length);
        await input.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        if (input.ReadByte() != -1)
            throw new InvalidDataException("媒体文件在读取期间发生变化。请重新选择文件。");
        return Create(data, local);
    }

    public static Uri LocalFileUri(string path) => new(LocalPath(path), UriKind.Absolute);

    private static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("请选择本机磁盘上的媒体文件。");
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full)!;
        if (OperatingSystem.IsWindows() && (root.Length != 3 || root[1] != ':' || full.AsSpan(2).Contains(':') ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram)))
            throw new InvalidDataException("请选择本机磁盘上的媒体文件。");
        string current = root;
        foreach (string segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("请选择媒体的实际文件位置。");
        }
        return full;
    }

    internal void Validate()
    {
        if (Bytes.IsDefaultOrEmpty || !Enum.IsDefined(Format) ||
            Detect(Bytes.AsSpan(), Extension) != Format || Identity(Bytes.AsSpan(), Format) != Id)
            throw new InvalidDataException("媒体资产的内容、格式或标识无效。");
    }

    internal static void ValidateAssets(ImmutableDictionary<Guid, SlideMediaAsset> assets)
    {
        if (assets is null || assets.Count > MaximumAssets ||
            assets.Values.Sum(asset => asset is null || asset.Bytes.IsDefault ? 0 : (long)asset.Bytes.Length) > MaximumDocumentBytes)
            throw new InvalidDataException("演示文稿超出 48 MB 的嵌入媒体总预算。");
        foreach (var (id, asset) in assets)
        {
            if (asset is null || asset.Id != id) throw new InvalidDataException("媒体资产标识无效。");
            asset.Validate();
        }
    }

    private static Guid Identity(ReadOnlySpan<byte> bytes, SlideMediaFormat format) =>
        StableIds.From($"slide-media-{format}", DocumentStore.Digest(bytes));

    private static SlideMediaFormat Detect(ReadOnlySpan<byte> bytes, string fileName)
    {
        if (bytes.Length is <= 0 or > MaximumFileBytes)
            throw new InvalidDataException("媒体文件大小必须在 1 B 至 24 MB 之间。");
        // Also accept a bare extension when validating an existing asset.
        string extension = fileName.StartsWith('.') && fileName.AsSpan(1).IndexOfAny('.', '/', '\\') < 0
            ? fileName : Path.GetExtension(fileName);
        return extension.ToLowerInvariant() switch
        {
            ".wav" when bytes.Length >= 44 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WAVE"u8) => SlideMediaFormat.Wave,
            ".mp3" when bytes.Length >= 10 && (bytes.StartsWith("ID3"u8) || bytes[0] == 0xff && (bytes[1] & 0xe6) == 0xe2) => SlideMediaFormat.Mp3,
            ".mp4" or ".m4v" when bytes.Length >= 16 && bytes[4..8].SequenceEqual("ftyp"u8) => SlideMediaFormat.Mp4,
            ".m4a" when bytes.Length >= 16 && bytes[4..8].SequenceEqual("ftyp"u8) => SlideMediaFormat.M4a,
            _ => throw new NotSupportedException("请选择有效的 WAV、MP3、M4A 或 MP4 视频文件。")
        };
    }
}

/// <summary>Media timing in source milliseconds. Trim values specify the amounts removed from each end.</summary>
public sealed record SlideMedia(SlideMediaKind Kind, string Name, Guid? EmbeddedAssetId = null, string? LinkedSource = null,
    double TrimStartMilliseconds = 0, double TrimEndMilliseconds = 0, double Volume = 1, bool Loop = false, bool ShowCaptions = false)
{
    public const double MaximumTrimMilliseconds = 24 * 60 * 60 * 1000;

    internal void Validate(ImmutableDictionary<Guid, SlideMediaAsset> assets)
    {
        if (!Enum.IsDefined(Kind) || string.IsNullOrWhiteSpace(Name) || Name.Length > 255 || Name.Any(char.IsControl) ||
            EmbeddedAssetId is { } id && (!assets.TryGetValue(id, out var asset) || asset.Kind != Kind || LinkedSource is not null) ||
            LinkedSource is not null && !IsValidLink(LinkedSource) ||
            !ValidTrim(TrimStartMilliseconds) || !ValidTrim(TrimEndMilliseconds) ||
            !double.IsFinite(Volume) || Volume is < 0 or > 1)
            throw new InvalidDataException("媒体的来源、裁剪或音量设置无效。");
    }

    internal static bool ValidTrim(double value) => double.IsFinite(value) && value is >= 0 and <= MaximumTrimMilliseconds;

    internal static bool IsValidLink(string value)
    {
        if (value.Length is 0 or > 2048 || value.Any(char.IsControl) || !Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var uri))
            return false;
        return !uri.IsAbsoluteUri || uri.IsFile || uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0;
    }
}

public sealed class SlideMediaBytesConverter : JsonConverter<ImmutableArray<byte>>
{
    public override ImmutableArray<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.ValueSpan.Length > (SlideMediaAsset.MaximumFileBytes + 2) / 3 * 4 ||
            reader.TokenType != JsonTokenType.String || !reader.TryGetBytesFromBase64(out var bytes) ||
            bytes.Length > SlideMediaAsset.MaximumFileBytes)
            throw new JsonException("媒体数据编码无效或超出文件预算。");
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    public override void Write(Utf8JsonWriter writer, ImmutableArray<byte> value, JsonSerializerOptions options)
        => writer.WriteBase64StringValue(value.AsSpan());
}
