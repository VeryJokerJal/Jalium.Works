using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Mail;

/// <summary>The common MAPI subset used by the MSG and PST readers.</summary>
internal abstract class MailMapiProperties
{
    private static readonly Encoding Unicode = new UnicodeEncoding(false, false, true);
    internal abstract bool Has(uint tag);
    internal abstract byte[]? ReadValue(uint tag, int maximumBytes);

    internal int? Number(ushort id)
    {
        var value = ReadValue(((uint)id << 16) | 3, 4);
        if (value is null) return null;
        if (value.Length != 4) throw new InvalidDataException("MAPI 整数属性长度无效。");
        return ReadInt32LittleEndian(value);
    }

    internal DateTimeOffset? Timestamp(ushort id)
    {
        var value = ReadValue(((uint)id << 16) | 0x40, 8);
        if (value is null) return null;
        if (value.Length != 8) throw new InvalidDataException("MAPI 时间属性长度无效。");
        try { return DateTimeOffset.FromFileTime(ReadInt64LittleEndian(value)).ToUniversalTime(); }
        catch (ArgumentOutOfRangeException) { throw new InvalidDataException("MAPI 时间超出范围。"); }
    }

    internal string? Text(ushort id, int codePage, int maximum = 8192)
    {
        uint tag = (uint)id << 16;
        if (ReadValue(tag | 0x1F, maximum) is { } unicode)
            return Unicode.GetString(unicode).TrimEnd('\0');
        return ReadValue(tag | 0x1E, maximum) is { } bytes ? Decode(bytes, codePage) : null;
    }

    internal static string Decode(byte[] data, int codePage)
    {
        Encoding encoding = codePage switch
        {
            1200 => Unicode, 1201 => new UnicodeEncoding(true, false, true), 65001 => new UTF8Encoding(false, true),
            20127 => Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            >= 1250 and <= 1258 or 932 or 936 or 949 or 950 or 28591 or 54936 =>
                CodePagesEncodingProvider.Instance.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                    ?? throw new NotSupportedException("当前平台不支持邮件声明的字符编码。"),
            _ => throw new NotSupportedException("邮件声明的字符编码不在导入范围内。")
        };
        return encoding.GetString(data).TrimEnd('\0').TrimStart('\uFEFF');
    }
}
