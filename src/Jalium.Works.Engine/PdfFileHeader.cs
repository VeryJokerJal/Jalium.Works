using System.Globalization;

namespace Jalium.Works.Engine;

internal static class PdfFileHeader
{
    private const int MaximumHeaderStart = 1024;

    internal static int Find(ReadOnlySpan<byte> file)
    {
        int end = Math.Min(file.Length, MaximumHeaderStart + 8);
        int start = 0;
        while (end - start >= 9)
        {
            int relative = file[start..end].IndexOf("%PDF-"u8);
            if (relative < 0) break;
            int candidate = start + relative;
            if (end - candidate >= 9 &&
                (file[candidate + 5] == '1' && file[candidate + 6] == '.' && file[candidate + 7] is >= (byte)'0' and <= (byte)'7' ||
                 file.Slice(candidate + 5, 3).SequenceEqual("2.0"u8)) &&
                file[candidate + 8] is (byte)'\r' or (byte)'\n')
                return candidate;
            start = candidate + 5;
        }
        return -1;
    }

    internal static bool HasOffsetHeader(ReadOnlySpan<byte> file)
    {
        int header = Find(file);
        return header > 0 && (HasStartXrefTarget(file[header..]) || HasStartXrefTarget(file, header + 9));
    }

    internal static bool HasStartXrefTarget(ReadOnlySpan<byte> file, int firstBodyByte = 9)
    {
        if (!TryReadStartXref(file, out int index, out int marker) || index < firstBodyByte) return false;
        var section = file[index..marker];
        return section.StartsWith("xref"u8) && section.Length > 4 && IsWhitespace(section[4]) ||
            SkipUnsigned(ref section) && SkipUnsigned(ref section) &&
            section.StartsWith("obj"u8) && section.Length > 3 && IsWhitespace(section[3]);
    }

    internal static bool TryReadStartXref(ReadOnlySpan<byte> bytes, out int offset, out int marker)
    {
        offset = marker = -1;
        int floor = Math.Max(9, bytes.Length - 4096);
        int eofEnd = StripWhitespace(bytes, bytes.Length, floor);
        if (eofEnd - 5 <= floor || !bytes[(eofEnd - 5)..eofEnd].SequenceEqual("%%EOF"u8)) return false;
        int numberEnd = StripWhitespace(bytes, eofEnd - 5, floor);
        if (numberEnd == eofEnd - 5) return false;
        int numberStart = numberEnd;
        while (numberStart > floor && IsDigit(bytes[numberStart - 1])) numberStart--;
        if (numberStart == numberEnd || !int.TryParse(bytes[numberStart..numberEnd], NumberStyles.None,
            CultureInfo.InvariantCulture, out offset)) return false;
        int markerEnd = StripWhitespace(bytes, numberStart, floor);
        marker = markerEnd - 9;
        return marker >= floor && markerEnd != numberStart && bytes[marker..markerEnd].SequenceEqual("startxref"u8) &&
            IsWhitespace(bytes[marker - 1]) && offset >= 9 && offset < marker;
    }

    private static bool SkipUnsigned(ref ReadOnlySpan<byte> bytes)
    {
        int position = 0;
        while (position < bytes.Length && IsDigit(bytes[position])) position++;
        if (position is 0 or > 10 || position == bytes.Length || !IsWhitespace(bytes[position])) return false;
        while (position < bytes.Length && IsWhitespace(bytes[position])) position++;
        bytes = bytes[position..];
        return true;
    }

    private static int StripWhitespace(ReadOnlySpan<byte> bytes, int point, int floor)
    {
        while (point > floor && IsWhitespace(bytes[point - 1])) point--;
        return point;
    }

    private static bool IsDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';
    private static bool IsWhitespace(byte value) => value is 0 or 9 or 10 or 12 or 13 or 32;
}
