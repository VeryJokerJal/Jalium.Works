using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

internal readonly record struct PptRecord(ushort Type, ushort Instance, byte Version, ReadOnlyMemory<byte> Data)
{
    internal const int HeaderSize = 8;

    internal static PptRecord Read(ReadOnlyMemory<byte> stream, int offset)
    {
        if (offset < 0 || offset > stream.Length - HeaderSize) throw Invalid("记录位置");
        var header = stream.Span.Slice(offset, HeaderSize);
        uint size = ReadUInt32LittleEndian(header[4..]);
        if (size > stream.Length - offset - HeaderSize) throw Invalid("记录长度");
        ushort options = ReadUInt16LittleEndian(header);
        return new(ReadUInt16LittleEndian(header[2..]), (ushort)(options >> 4), (byte)(options & 15),
            stream.Slice(offset + HeaderSize, (int)size));
    }

    internal static IEnumerable<PptRecord> ReadSequence(ReadOnlyMemory<byte> stream)
    {
        for (int offset = 0; offset < stream.Length;)
        {
            var item = Read(stream, offset);
            offset += HeaderSize + item.Data.Length;
            yield return item;
        }
    }

    internal IEnumerable<PptRecord> Children => ReadSequence(Data);
    internal PptRecord Child(ushort type) => Children.FirstOrDefault(item => item.Type == type);
    internal uint UInt32(int offset) => ReadUInt32LittleEndian(Bytes(offset, sizeof(uint)));
    internal int Int32(int offset) => ReadInt32LittleEndian(Bytes(offset, sizeof(int)));
    internal ushort UInt16(int offset) => ReadUInt16LittleEndian(Bytes(offset, sizeof(ushort)));
    internal short Int16(int offset) => ReadInt16LittleEndian(Bytes(offset, sizeof(short)));
    internal byte Byte(int offset) => Bytes(offset, 1)[0];

    private ReadOnlySpan<byte> Bytes(int offset, int length)
    {
        if (offset < 0 || offset > Data.Length - length) throw Invalid("记录字段");
        return Data.Span.Slice(offset, length);
    }

    internal static InvalidDataException Invalid(string field) => new($"PowerPoint 二进制演示文稿的{field}无效。");
}
