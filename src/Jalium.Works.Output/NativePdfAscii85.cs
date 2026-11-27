namespace Jalium.Works.Output;

internal static class NativePdfAscii85
{
    internal static int Decode(ReadOnlySpan<byte> source, Span<byte> destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ulong value = 0;
        int digits = 0, written = 0;
        for (int index = 0; index < source.Length; index++)
        {
            CheckCancellation(index, token);
            byte current = source[index];
            if (NativePdfStructureCursor.IsWhitespace(current)) continue;
            if (current == '~')
            {
                if (++index == source.Length || source[index] != '>' || digits == 1) throw NativePdfStructure.Invalid();
                for (index++; index < source.Length; index++)
                {
                    CheckCancellation(index, token);
                    if (!NativePdfStructureCursor.IsWhitespace(source[index])) throw NativePdfStructure.Invalid();
                }
                if (digits > 1)
                {
                    // Complete the partial group with digit 84 before dropping the padding bytes.
                    for (int pad = digits; pad < 5; pad++) value = value * 85 + 84;
                    WriteGroup(value, digits - 1, destination[written..]);
                    written += digits - 1;
                }
                token.ThrowIfCancellationRequested();
                return written;
            }
            if (current == 'z')
            {
                if (digits != 0) throw NativePdfStructure.Invalid();
                WriteGroup(0, 4, destination[written..]);
                written += 4;
                continue;
            }
            if (current is < (byte)'!' or > (byte)'u') throw NativePdfStructure.Invalid();
            value = value * 85 + (uint)(current - '!');
            if (++digits == 5)
            {
                WriteGroup(value, 4, destination[written..]);
                written += 4;
                digits = 0;
                value = 0;
            }
        }
        throw NativePdfStructure.Invalid();
    }

    private static void WriteGroup(ulong value, int count, Span<byte> output)
    {
        if (value > uint.MaxValue || count > output.Length) throw NativePdfStructure.Invalid();
        for (int index = 0; index < count; index++)
            output[index] = (byte)(value >> (24 - index * 8));
    }

    private static void CheckCancellation(int index, CancellationToken token)
    {
        if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
    }
}
