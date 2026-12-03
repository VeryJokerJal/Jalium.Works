using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

internal static class Biff
{
    internal const int RowLimit = 65_536, ColumnLimit = 256, PayloadLimit = 8_224, TextLimit = 32_767;
    internal const ushort Bof = 0x0809, Eof = 0x000a, Continue = 0x003c;

    internal static InvalidDataException Invalid(string part) => new($"XLS 的{part}无效或超出容量。");

    internal static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, int offset, int count)
    {
        if (offset < 0 || count < 0 || offset > data.Length - count) throw Invalid("记录字段");
        return data.Slice(offset, count);
    }

    internal static ReadOnlyMemory<byte> Slice(ReadOnlyMemory<byte> data, int offset, int count)
    {
        if (offset < 0 || count < 0 || offset > data.Length - count) throw Invalid("记录");
        return data.Slice(offset, count);
    }

    internal static byte Byte(ReadOnlySpan<byte> data, int offset) => Slice(data, offset, 1)[0];
    internal static ushort U16(ReadOnlySpan<byte> data, int offset) => ReadUInt16LittleEndian(Slice(data, offset, 2));
    internal static uint U32(ReadOnlySpan<byte> data, int offset) => ReadUInt32LittleEndian(Slice(data, offset, 4));
    internal static double Double(ReadOnlySpan<byte> data, int offset) => ReadDoubleLittleEndian(Slice(data, offset, 8));

    internal static BiffRecord Record(ReadOnlyMemory<byte> stream, int offset)
    {
        var span = stream.Span;
        ushort type = U16(span, offset);
        int length = U16(span, offset + 2);
        if (length > PayloadLimit) throw Invalid("记录长度");
        return new(type, Slice(stream, offset + 4, length), offset + 4 + length);
    }

    internal static string Unicode(ReadOnlySpan<byte> data, int offset, int count, bool wide)
    {
        var raw = Slice(data, offset, count * (wide ? 2 : 1));
        return wide ? Encoding.Unicode.GetString(raw) : Encoding.Latin1.GetString(raw);
    }

    internal static string ShortString(ReadOnlySpan<byte> data, int offset) =>
        Unicode(data, offset + 2, Byte(data, offset), (Byte(data, offset + 1) & 1) != 0);

    internal static string? Error(byte code) => code switch
    {
        0 => "#NULL!", 7 => "#DIV/0!", 15 => "#VALUE!", 23 => "#REF!", 29 => "#NAME?",
        36 => "#NUM!", 42 => "#N/A", _ => null
    };

    internal static int ErrorCode(string? text) => text switch
    {
        "#NULL!" => 0, "#DIV/0!" => 7, "#VALUE!" => 15, "#REF!" => 23, "#NAME?" => 29,
        "#NUM!" => 36, "#N/A" => 42, _ => -1
    };
}

internal readonly record struct BiffRecord(ushort Type, ReadOnlyMemory<byte> Data, int Next)
{
    internal byte Byte(int offset) => Biff.Byte(Data.Span, offset);
    internal ushort U16(int offset) => Biff.U16(Data.Span, offset);
    internal uint U32(int offset) => Biff.U32(Data.Span, offset);
}

/// <summary>Tracks continuation boundaries independently of the string's UTF-16 offsets.</summary>
internal sealed class BiffStringReader(IReadOnlyList<ReadOnlyMemory<byte>> records, int offset = 0)
{
    private int _record;
    private int _offset = offset;

    internal byte Byte()
    {
        if (_offset == Current.Length) Advance();
        return Biff.Byte(Current, _offset++);
    }

    internal ushort Word() => (ushort)(Byte() | (Byte() << 8));
    internal uint Dword() => Word() | ((uint)Word() << 16);
    private ReadOnlySpan<byte> Current => records[_record].Span;

    private void Advance()
    {
        if (++_record >= records.Count || records[_record].IsEmpty) throw Biff.Invalid("字符串续记录");
        _offset = 0;
    }

    internal string RichString(out bool hasFormatting)
    {
        int count = Word();
        var flags = Byte();
        int runs = (flags & 8) != 0 ? Word() : 0;
        uint extra = (flags & 4) != 0 ? Dword() : 0;
        hasFormatting = runs != 0 || extra != 0;
        var text = Characters(count, (flags & 1) != 0);
        if (extra > DocumentStore.MaximumFileBytes) throw Biff.Invalid("字符串扩展");
        Skip(runs * 4 + (int)extra);
        return text;
    }

    internal string String()
    {
        int count = Word();
        return Characters(count, (Byte() & 1) != 0);
    }

    private string Characters(int count, bool wide)
    {
        if (count > Biff.TextLimit) throw Biff.Invalid("字符串长度");
        var text = new char[count];
        for (int index = 0; index < count; index++)
        {
            if (_offset == Current.Length)
            {
                Advance();
                wide = (Byte() & 1) != 0;
            }
            if (_offset >= Current.Length || wide && _offset + 1 >= Current.Length)
                throw Biff.Invalid("字符串续记录");
            text[index] = wide ? (char)Biff.U16(Current, _offset) : (char)Current[_offset];
            _offset += wide ? 2 : 1;
        }
        for (int index = 0; index < text.Length; index++)
        {
            if (!char.IsSurrogate(text[index])) continue;
            if (index + 1 < text.Length && char.IsSurrogatePair(text[index], text[index + 1])) index++;
            else text[index] = '\ufffd';
        }
        return new string(text);
    }

    private void Skip(int count)
    {
        while (count > 0)
        {
            if (_offset == Current.Length) Advance();
            int step = Math.Min(count, Current.Length - _offset);
            _offset += step;
            count -= step;
        }
    }
}
