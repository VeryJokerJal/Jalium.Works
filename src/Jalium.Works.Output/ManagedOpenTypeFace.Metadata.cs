using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace Jalium.Works.Output;

internal readonly record struct OpenTypeFontStyle(int Weight, int Width, bool Italic, bool HasEmbeddingFlags, ushort EmbeddingFlags);

internal readonly record struct OpenTypeFontMetadata(int CollectionIndex, string FamilyName, string LegacyFamilyName,
    string? PostScriptName, OpenTypeFontStyle Style, bool IsVariable, bool CanReadOutlines, bool CanReadCffOutlines, string[] Aliases);

internal sealed partial class ManagedOpenTypeFace
{
    private const uint VariationTag = 0x66766172;
    private const int MaxNameBytes = 256 * 1024;
    internal const int MaxCatalogAliases = 32;
    internal const int MaxSourceBytes = MaxFontBytes;

    // Metadata discovery avoids touching font outlines or charmaps. A matched face must still be opened normally before rendering.
    internal static bool TryReadCatalogMetadata(Stream stream, ref long byteBudget, out List<OpenTypeFontMetadata> faces)
    {
        faces = [];
        long length = stream.Length;
        Span<byte> header = stackalloc byte[12];
        if (length is < 12 or > MaxFontBytes || !ReadAt(stream, 0, header, ref byteBudget)) return false;
        uint signature = U32(header, 0);
        if (SupportedFlavor(signature))
        {
            if (!TryReadFaceMetadata(stream, 0, 0, length, ref byteBudget, out var face)) return false;
            faces.Add(face);
            return true;
        }
        if (signature != Collection || U32(header, 4) is not (0x00010000 or 0x00020000) ||
            U32(header, 8) is < 1 or > MaxFaces) return false;

        int count = (int)U32(header, 8);
        Span<byte> faceOffsets = stackalloc byte[count * 4];
        if (faceOffsets.Length > length - 12 || !ReadAt(stream, 12, faceOffsets, ref byteBudget)) return false;
        bool complete = true;
        for (int index = 0; index < count; index++)
        {
            if (TryReadFaceMetadata(stream, index, U32(faceOffsets, index * 4), length, ref byteBudget, out var face))
                faces.Add(face);
            else
                complete = false;
        }
        return complete;
    }

    private static bool TryReadFaceMetadata(Stream stream, int index, long offset, long length, ref long byteBudget,
        out OpenTypeFontMetadata face)
    {
        face = default;
        Span<byte> header = stackalloc byte[12];
        if (offset > length - header.Length || !ReadAt(stream, offset, header, ref byteBudget)) return false;
        int tableCount = U16(header, 4);
        if (!SupportedFlavor(U32(header, 0)) || tableCount is < 1 or > MaxTables) return false;
        Span<byte> directory = stackalloc byte[tableCount * 16];
        if (directory.Length > length - offset - header.Length ||
            !ReadAt(stream, offset + header.Length, directory, ref byteBudget) ||
            !TryReadTableDirectory(directory, length, out var tables) ||
            !TryGetMetadataTables(tables, out var head, out var maxp, out var name))
            return false;

        Span<byte> headBytes = stackalloc byte[54], maxpBytes = stackalloc byte[6];
        if (!ReadAt(stream, head.Offset, headBytes, ref byteBudget) || !ReadAt(stream, maxp.Offset, maxpBytes, ref byteBudget) ||
            U32(headBytes, 12) != 0x5F0F3CF5 || U16(headBytes, 18) is < 16 or > 16384 || U16(maxpBytes, 4) == 0)
            return false;

        Span<byte> os2Bytes = stackalloc byte[Math.Min(64, tables.GetValueOrDefault(Os2Tag).Length)];
        if (!os2Bytes.IsEmpty && !ReadAt(stream, tables[Os2Tag].Offset, os2Bytes, ref byteBudget)) return false;
        var style = ReadStyle(headBytes, os2Bytes);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = ReadCatalogNames(stream, name, aliases, ref byteBudget);
        if (names.FamilyName.Length == 0) return false;
        aliases.Add(names.FamilyName);
        if (names.LegacyFamily is { } legacy) aliases.Add(legacy);
        int offsetFormat = I16(headBytes, 50);
        bool canReadOutlines = tables.ContainsKey(GlyfTag) && offsetFormat is 0 or 1 &&
            tables.GetValueOrDefault(LocaTag).Length >= (U16(maxpBytes, 4) + 1) * (offsetFormat == 1 ? 4 : 2);
        bool variable = tables.ContainsKey(VariationTag);
        bool canReadCffOutlines = U32(header, 0) == PostScript && !variable && tables.GetValueOrDefault(CffTag).Length > 0;
        face = new(index, names.FamilyName, names.LegacyFamily ?? names.FamilyName, names.PostScript,
            style, variable, canReadOutlines, canReadCffOutlines, [.. aliases]);
        return true;
    }

    private static bool TryGetMetadataTables(Dictionary<uint, TableRecord> tables, out TableRecord head,
        out TableRecord maxp, out TableRecord name)
    {
        head = tables.GetValueOrDefault(HeadTag);
        maxp = tables.GetValueOrDefault(MaxpTag);
        name = tables.GetValueOrDefault(NameTag);
        return head.Length >= 54 && maxp.Length >= 6 && name.Length is >= 6 and <= MaxNameBytes &&
            tables.GetValueOrDefault(HheaTag).Length >= 36 && tables.GetValueOrDefault(HmtxTag).Length >= 4 &&
            tables.GetValueOrDefault(CmapTag).Length >= 4;
    }

    private static FontNames ReadCatalogNames(Stream stream, TableRecord name, HashSet<string> aliases, ref long byteBudget)
    {
        if (name.Length > byteBudget) return default;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(name.Length);
        try
        {
            var span = buffer.AsSpan(0, name.Length);
            return ReadAt(stream, name.Offset, span, ref byteBudget) ? ReadNames(span, aliases) : default;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool ReadAt(Stream stream, long offset, Span<byte> bytes, ref long byteBudget)
    {
        if (bytes.Length > byteBudget) return false;
        byteBudget -= bytes.Length;
        stream.Position = offset;
        stream.ReadExactly(bytes);
        return true;
    }
}
