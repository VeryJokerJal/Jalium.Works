namespace Jalium.Works.Output;

internal static class NativePdfStringBytes
{
    internal static int Decode(ReadOnlySpan<byte> token, Span<byte> output)
    {
        if (token.Length < 2) throw NativePdfStructure.Invalid();
        var body = token[1..^1];
        return (token[0], token[^1]) switch
        {
            ((byte)'(', (byte)')') => DecodeLiteral(body, output),
            ((byte)'<', (byte)'>') => NativePdfAsciiHex.DecodeDigits(body, output),
            _ => throw NativePdfStructure.Invalid()
        };
    }

    private static int DecodeLiteral(ReadOnlySpan<byte> body, Span<byte> output)
    {
        int length = 0;
        for (int i = 0; i < body.Length; i++)
        {
            byte value = body[i];
            if (value == '\\')
            {
                if (++i == body.Length) throw NativePdfStructure.Invalid();
                value = body[i];
                if (value is (byte)'\r' or (byte)'\n')
                {
                    if (value == '\r' && i + 1 < body.Length && body[i + 1] == '\n') i++;
                    continue;
                }
                if (IsOctal(value))
                {
                    int number = value - '0';
                    for (int end = Math.Min(i + 2, body.Length - 1); i < end && IsOctal(body[i + 1]);)
                        number = number * 8 + body[++i] - '0';
                    value = (byte)number;
                }
                else value = value switch
                {
                    (byte)'n' => (byte)'\n',
                    (byte)'r' => (byte)'\r',
                    (byte)'t' => (byte)'\t',
                    (byte)'b' => (byte)'\b',
                    (byte)'f' => (byte)'\f',
                    _ => value
                };
            }
            else if (value == '\r')
            {
                if (i + 1 < body.Length && body[i + 1] == '\n') i++;
                value = (byte)'\n';
            }
            output[length++] = value;
        }
        return length;
    }

    private static bool IsOctal(byte value) => value is >= (byte)'0' and <= (byte)'7';
}
