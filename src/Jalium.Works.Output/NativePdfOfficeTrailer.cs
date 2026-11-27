using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfHybridAttachment(string MediaType, NativePdfReference Reference);

internal sealed partial class NativePdfStructure
{
    // The producer checksum describes the original bytes through the last classic xref row.
    private bool IsOfficeTrailerChecksum(NativePdfValueRange value) =>
        CursorFor(value).Next == '/' && ReadName(value) is { Length: 32 } checksum &&
        checksum.All(char.IsAsciiHexDigit);

    private List<NativePdfHybridAttachment> ReadHybridAttachments()
    {
        if (!_trailer!.TryGetValue("AdditionalStreams", out var value)) return [];
        var array = CursorFor(value);
        if (array.TryKeyword("null"u8) && array.AtEnd) return [];
        array.OpenArray();
        var attachments = new List<NativePdfHybridAttachment>();
        while (!array.TryCloseArray())
        {
            string type = array.ReadName();
            if (attachments.Count >= 64 || type is not
                ("application/vnd.oasis.opendocument.text" or "application/vnd.oasis.opendocument.spreadsheet" or
                 "application/vnd.oasis.opendocument.presentation" or "application/vnd.oasis.opendocument.graphics")) throw Invalid();
            var reference = array.ReadReference();
            var stream = ReadExcerptInlineStream(reference);
            if (stream.End == stream.Start) throw Invalid();
            attachments.Add(new(type, reference));
        }
        if (!array.AtEnd) throw Invalid();
        return attachments;
    }

    private bool HasValidOfficeHybridChecksum() => TryReadOfficeHybridChecksum(out _, out bool matches) && matches;

    private bool TryReadOfficeHybridChecksum([NotNullWhen(true)] out string? producerChecksum, out bool matches)
    {
        producerChecksum = null;
        matches = false;
        var trailer = _trailer!;
        if (_structuralStreams.Count != 0 || trailer.ContainsKey("Prev") ||
            !trailer.TryGetValue("DocChecksum", out var checksum) || !IsOfficeTrailerChecksum(checksum)) return false;

        var bytes = _input.Span;
        var (xref, tail) = ReadTail(bytes);
        if (!bytes[xref..].StartsWith("xref"u8)) return false;
        int firstValue = trailer.Values.Min(value => value.Start);
        if (firstValue <= xref) return false;
        int relative = bytes[xref..firstValue].LastIndexOf("trailer"u8);
        if (relative <= 0) return false;
        int boundary = xref + relative;
        if (!NativePdfStructureCursor.IsWhitespace(bytes[boundary - 1])) return false;
        var cursor = Cursor(boundary, tail);
        if (!cursor.TryKeyword("trailer"u8)) return false;
        var originalTrailer = cursor.ReadDictionary();
        if (!cursor.AtEnd || !originalTrailer.TryGetValue("DocChecksum", out var originalChecksum) ||
            originalChecksum != checksum) return false;

        // LibreOffice hashes the original prefix through the last classic xref row.
        Span<byte> digest = stackalloc byte[16];
        MD5.HashData(bytes[..boundary], digest);
        producerChecksum = ReadName(checksum);
        matches = producerChecksum.Equals(Convert.ToHexString(digest), StringComparison.OrdinalIgnoreCase);
        return true;
    }
}
