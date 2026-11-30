using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static string DecodeSpreadsheetString(string text)
    {
        int start = text.IndexOf('_');
        if (start < 0) return text;
        StringBuilder? decoded = null;
        int cursor = 0;
        for (int index = start; index < text.Length - 6; index++)
        {
            if (!TrySpreadsheetEscape(text.AsSpan(index), out char value)) continue;
            decoded ??= new StringBuilder(text.Length);
            decoded.Append(text.AsSpan(cursor, index - cursor)).Append(value);
            cursor = index + 7;
            index += 6;
        }
        return decoded is null ? text : decoded.Append(text.AsSpan(cursor)).ToString();
    }

    private static string EncodeSpreadsheetString(string text)
    {
        StringBuilder? encoded = null;
        int cursor = 0;
        for (int index = 0; index < text.Length; index++)
        {
            char value = text[index];
            if (value == '_' && TrySpreadsheetEscape(text.AsSpan(index), out _))
                AppendEscape('_', index);
            else if (value == '\r' || value < ' ' && value is not ('\t' or '\n') || value is '\ufffe' or '\uffff' ||
                char.IsSurrogate(value) && !IsPairedSurrogate(text, index))
                AppendEscape(value, index);
        }
        return encoded is null ? text : encoded.Append(text.AsSpan(cursor)).ToString();

        void AppendEscape(char value, int index)
        {
            encoded ??= new StringBuilder(text.Length + 8);
            encoded.Append(text.AsSpan(cursor, index - cursor)).Append("_x")
                .Append(((ushort)value).ToString("X4", CultureInfo.InvariantCulture)).Append('_');
            cursor = index + 1;
        }
    }

    private static bool IsPairedSurrogate(string text, int index) => char.IsHighSurrogate(text[index])
        ? index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])
        : index > 0 && char.IsHighSurrogate(text[index - 1]);

    private static bool TrySpreadsheetEscape(ReadOnlySpan<char> text, out char value)
    {
        if (text.Length >= 7 && text[0] == '_' && text[1] == 'x' && text[6] == '_' &&
            ushort.TryParse(text.Slice(2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code))
        {
            value = (char)code;
            return true;
        }
        value = default;
        return false;
    }
}
