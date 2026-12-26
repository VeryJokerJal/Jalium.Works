using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum TextFontFaceStyle { Regular, Bold, Italic, BoldItalic }

/// <summary>A static TrueType program licensed for editable embedding in this document.</summary>
public sealed record TextEmbeddedFont(TextFontFaceStyle Style,
    [property: JsonConverter(typeof(TextFontBytesConverter))] ImmutableArray<byte> Bytes, bool IsSubset = false);

/// <summary>A requested family, its optional replacement and the document's own face programs.</summary>
public sealed record TextDocumentFont(string Family, string? AlternateName = null)
{
    public ImmutableArray<TextEmbeddedFont> Faces { get; init; } = [];
}

public sealed record TextFontTable(ImmutableArray<TextDocumentFont> Families)
{
    internal const int MaximumFamilies = 256, MaximumFaces = 32;
    internal const int MaximumFaceBytes = 24 * 1024 * 1024, MaximumBytes = 48 * 1024 * 1024;

    internal void Validate()
    {
        if (Families.IsDefaultOrEmpty) throw new InvalidDataException("文档字体清单不能为空。");
        if (Families.Length > MaximumFamilies)
            throw new InvalidDataException($"字体清单超出 {MaximumFamilies} 个字体系列的文档预算。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int faces = 0;
        long bytes = 0;
        foreach (var family in Families)
        {
            if (family is null || !ValidFamily(family.Family) || !names.Add(family.Family) || family.Faces.IsDefault ||
                family.Faces.Length > 4 || family.Faces.IsEmpty && family.AlternateName is null ||
                family.AlternateName is { } alternate && (!ValidFamily(alternate) ||
                    string.Equals(family.Family, alternate, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("文档字体名称、替换规则或字形样式无效。");
            var styles = new HashSet<TextFontFaceStyle>();
            foreach (var font in family.Faces)
                if (font is null || font.Bytes.IsDefaultOrEmpty || !Enum.IsDefined(font.Style) || !styles.Add(font.Style) || ++faces > MaximumFaces ||
                    (bytes += font.Bytes.Length) > MaximumBytes || !CanEmbed(font.Bytes.AsSpan(), font.IsSubset))
                    throw new InvalidDataException("字体超出文档预算，或其格式和许可不支持可编辑嵌入。");
        }
    }

    internal static bool ValidFamily(string? value)
    {
        if (value is not { Length: > 0 and <= 128 } || value.AsSpan().Trim().Length != value.Length || value.Any(char.IsControl))
            return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }

    internal static bool CanEmbed(ReadOnlySpan<byte> data, bool subset = false)
    {
        if (data.Length is < 32 or > MaximumFaceBytes ||
            BinaryPrimitives.ReadUInt32BigEndian(data) != 0x00010000) return false;
        int count = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        int directoryEnd = 12 + count * 16;
        if (count is < 1 or > 192 || directoryEnd > data.Length) return false;
        const uint Os2Tag = 0x4F532F32, VariableTag = 0x66766172;
        var tags = new HashSet<uint>();
        ReadOnlySpan<byte> metrics = default;
        for (int index = 12; index < directoryEnd; index += 16)
        {
            var entry = data[index..];
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(entry);
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(entry[12..]);
            if (!tags.Add(tag) || tag == VariableTag || offset < directoryEnd || offset > data.Length || length > data.Length - offset)
                return false;
            if (tag == Os2Tag) metrics = data.Slice((int)offset, (int)length);
        }
        // The renderer also checks the outlines, names and character map before using the face.
        if (metrics.Length < 10 || !tags.Contains(0x676C7966) || !tags.Contains(0x6C6F6361) ||
            !tags.Contains(0x68656164) || !tags.Contains(0x6D617870) || !tags.Contains(0x636D6170))
            return false;
        const ushort NoSubsetting = 0x0100;
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(metrics[8..]);
        if (subset && (flags & NoSubsetting) != 0) return false;
        int permissions = flags & ~NoSubsetting;
        return permissions is 0 or 8 ||
            permissions == 12 && BinaryPrimitives.ReadUInt16BigEndian(metrics) <= 2;
    }
}

public sealed record SetTextFontTable(TextFontTable? FontTable) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持文档字体。");
        if (text.FontTable == FontTable) return text;
        FontTable?.Validate();
        return text with { FontTable = FontTable };
    }
}

internal sealed class TextFontBytesConverter : JsonConverter<ImmutableArray<byte>>
{
    public override ImmutableArray<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        long length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
        if (reader.TokenType != JsonTokenType.String || length > (TextFontTable.MaximumFaceBytes + 2L) / 3 * 4 ||
            !reader.TryGetBytesFromBase64(out var bytes) || bytes.Length > TextFontTable.MaximumFaceBytes)
            throw new JsonException("字体数据编码无效或超出单个字形的预算。");
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    public override void Write(Utf8JsonWriter writer, ImmutableArray<byte> value, JsonSerializerOptions options) =>
        writer.WriteBase64StringValue(value.AsSpan());
}
