namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private sealed record CompositionInfo(NativePdfReference? Reference, NativePdfValueRange Body,
        Dictionary<string, NativePdfValueRange> Fields);

    private CompositionInfo? ReadCompositionInfo()
    {
        if (!_trailer!.TryGetValue("Info", out var value)) return null;
        var cursor = OpenPageValue(value, out bool indirect);
        if (cursor.TryKeyword("null"u8))
        {
            FinishPageValue(ref cursor, indirect);
            return null;
        }
        cursor.SkipTrivia();
        int start = cursor.Position;
        var fields = cursor.ReadDictionary();
        int end = cursor.Position;
        FinishPageValue(ref cursor, indirect);
        return new(indirect ? ReadReference(value) : null, new(start, end), fields);
    }

    private NativePdfValueRange? ReadCompositionText(NativePdfValueRange value)
    {
        var cursor = OpenPageValue(value, out bool indirect);
        if (cursor.TryKeyword("null"u8))
        {
            FinishPageValue(ref cursor, indirect);
            return null;
        }
        if (cursor.AtDictionary || cursor.Next is not ((byte)'(' or (byte)'<')) throw Invalid();
        var text = TakeExcerptValue(ref cursor);
        FinishPageValue(ref cursor, indirect);
        return text;
    }

    private string? ReadPermanentFileId()
    {
        if (!_trailer!.TryGetValue("ID", out var value)) return null;
        var cursor = OpenPageValue(value, out bool indirect);
        if (cursor.TryKeyword("null"u8))
        {
            FinishPageValue(ref cursor, indirect);
            return null;
        }
        cursor.OpenArray();
        string permanent = ReadFileIdentifier(TakeExcerptValue(ref cursor));
        _ = ReadFileIdentifier(TakeExcerptValue(ref cursor));
        if (!cursor.TryCloseArray()) throw Invalid();
        FinishPageValue(ref cursor, indirect);
        return permanent;
    }

    private string ReadFileIdentifier(NativePdfValueRange value)
    {
        if (ReadCompositionText(value) is not { } text) throw Invalid();
        var raw = _input.Span[text.Start..text.End];
        if (raw[0] == '<')
        {
            var cursor = CursorFor(text);
            Span<byte> bytes = stackalloc byte[64];
            int hexBytes = cursor.ReadHexString(bytes);
            return hexBytes != 0 && cursor.AtEnd ? Convert.ToHexString(bytes[..hexBytes]) : throw Invalid();
        }
        if (raw.Length > 1024) throw Invalid();
        Span<byte> decoded = stackalloc byte[raw.Length];
        int count = NativePdfStringBytes.Decode(raw, decoded);
        return count is > 0 and <= 64 ? Convert.ToHexString(decoded[..count]) : throw Invalid();
    }
}
