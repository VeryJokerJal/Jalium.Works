namespace Jalium.Works.Output;

internal static class NativePdfAsciiHex
{
    internal static int DecodeStream(ReadOnlySpan<byte> bytes, Span<byte> output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int marker = bytes.IndexOf((byte)'>');
        if (marker < 0) throw NativePdfStructure.Invalid();
        for (int index = marker + 1; index < bytes.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!NativePdfStructureCursor.IsWhitespace(bytes[index])) throw NativePdfStructure.Invalid();
        }
        return DecodeDigits(bytes[..marker], output, token);
    }

    internal static int DecodeDigits(ReadOnlySpan<byte> bytes, Span<byte> output, CancellationToken token = default)
    {
        int length = 0, high = -1;
        for (int index = 0; index < bytes.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            byte digit = bytes[index];
            if (NativePdfStructureCursor.IsWhitespace(digit)) continue;
            int value = digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - '0',
                >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => digit - 'A' + 10,
                _ => throw NativePdfStructure.Invalid()
            };
            if (high < 0) high = value;
            else
            {
                if (length == output.Length) throw NativePdfStructure.Invalid();
                output[length++] = (byte)(high * 16 + value);
                high = -1;
            }
        }
        if (high >= 0)
        {
            if (length == output.Length) throw NativePdfStructure.Invalid();
            output[length++] = (byte)(high * 16);
        }
        token.ThrowIfCancellationRequested();
        return length;
    }
}
