using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>The original VBA project part of a macro-enabled PowerPoint package.</summary>
public sealed record PresentationVbaProject([property: JsonConverter(typeof(OfficeVbaBytesConverter))] ImmutableArray<byte> Bytes)
{
    internal const int MaximumBytes = OfficeVbaPayload.MaximumBytes;

    internal void Validate()
    {
        if (!IsProjectPart(Bytes.AsSpan())) throw new InvalidDataException("VBA 项目部件无效或超出 Office 部件预算。");
    }

    internal static bool IsProjectPart(ReadOnlySpan<byte> bytes) => OfficeVbaPayload.IsProjectPart(bytes);
}

internal static class OfficeVbaPayload
{
    internal const int MaximumBytes = 48 * 1024 * 1024;

    internal static bool IsProjectPart(ReadOnlySpan<byte> bytes) =>
        bytes.Length is >= 512 and <= MaximumBytes && CompoundFileReader.Matches(bytes);
}

internal sealed class OfficeVbaBytesConverter : JsonConverter<ImmutableArray<byte>>
{
    public override ImmutableArray<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        long length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
        if (reader.TokenType != JsonTokenType.String || length > (OfficeVbaPayload.MaximumBytes + 2) / 3 * 4 ||
            !reader.TryGetBytesFromBase64(out var bytes) || bytes.Length > OfficeVbaPayload.MaximumBytes)
            throw new JsonException("VBA 项目编码无效或超出 Office 部件预算。");
        return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    public override void Write(Utf8JsonWriter writer, ImmutableArray<byte> value, JsonSerializerOptions options) =>
        writer.WriteBase64StringValue(value.AsSpan());
}
