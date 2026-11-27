using System.Text;

namespace Jalium.Works.Output;

internal static class NativePdfTextString
{
    private static readonly UnicodeEncoding Utf16 = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static string Decode(ReadOnlySpan<byte> bytes, bool allowUtf8)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xfe && bytes[1] == 0xff)
            return DecodeUnicode(Utf16, bytes[2..]);
        if (bytes.StartsWith("\uFEFF"u8))
            return allowUtf8 ? DecodeUnicode(Utf8, bytes[3..]) : throw NativePdfStructure.Invalid();

        const string accents = "˘ˇˆ˙˝˛˚˜";
        const string punctuation = "•†‡…—–ƒ⁄‹›−‰„“”‘’‚™ﬁﬂŁŒŠŸŽıłœšž";
        char[] text = new char[bytes.Length];
        for (int index = 0; index < bytes.Length; index++)
        {
            byte value = bytes[index];
            text[index] = value switch
            {
                >= 0x18 and <= 0x1f => accents[value - 0x18],
                >= 0x80 and <= 0x9e => punctuation[value - 0x80],
                0xa0 => '€',
                0x7f or 0x9f or 0xad => throw NativePdfStructure.Invalid(),
                _ => (char)value
            };
        }
        return new string(text);
    }

    private static string DecodeUnicode(Encoding codec, ReadOnlySpan<byte> bytes)
    {
        string text = codec.GetString(bytes);
        return text.Contains('\u001b') ? throw NativePdfStructure.Invalid() : text;
    }
}
