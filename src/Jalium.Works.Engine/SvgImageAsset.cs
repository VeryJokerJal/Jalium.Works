using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>Original bytes and intrinsic CSS pixel dimensions of a passive SVG image.</summary>
public sealed record SvgImageAsset([property: JsonConverter(typeof(RasterBytesConverter))] ImmutableArray<byte> Bytes)
{
    public const int MaximumBytes = SlideVisualAsset.MaximumSvgBytes;
    internal const string MediaType = "image/svg+xml";

    internal static bool IsSvgPath(string source)
    {
        int suffix = source.IndexOfAny(['?', '#']);
        return source.AsSpan(0, suffix < 0 ? source.Length : suffix).EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
    }
    private static readonly ConditionalWeakTable<SvgImageAsset, ParsedSvg> ParsedImages = new();

    private ParsedSvg Parsed => ParsedImages.GetValue(this, static source =>
        new(SlideSvgDrawing.Read(source.Bytes.AsSpan()), StableIds.From("svg-image", DocumentStore.Digest(source.Bytes.AsSpan()))));

    [JsonIgnore]
    public double Width => Drawing.Width;
    [JsonIgnore]
    public double Height => Drawing.Height;

    internal SlideSvgDrawing Drawing => Parsed.Drawing;
    internal Guid ContentId => Parsed.ContentId;
    internal void Validate() => _ = Drawing;

    public static SvgImageAsset Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw new InvalidDataException("SVG 超出文件预算。");
        var source = new SvgImageAsset(ImmutableArray.Create(bytes.ToArray()));
        source.Validate();
        return source;
    }

    public static async Task<SvgImageAsset> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length is < 1 or > MaximumBytes) throw new InvalidDataException("SVG 超出文件预算。");
        var bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
        await file.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (file.ReadByte() != -1) throw new InvalidDataException("图片在读取期间发生变化。");
        return Read(bytes);
    }

    private sealed record ParsedSvg(SlideSvgDrawing Drawing, Guid ContentId);
}
