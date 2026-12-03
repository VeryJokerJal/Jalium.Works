using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Tests;

internal static class MiniCompoundFixture
{
    internal static byte[] Create(string documentName, byte[] document, string tableName, byte[] table, int unit)
    {
        const uint End = 0xffff_fffe, Free = 0xffff_ffff;
        int docMiniCount = (document.Length + 63) / 64, tableMiniCount = (table.Length + 63) / 64;
        int miniLength = (docMiniCount + tableMiniCount) * 64, rootSectors = (miniLength + unit - 1) / unit;
        var file = new byte[(4 + rootSectors) * unit];
        new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 }.CopyTo(file, 0);
        Put16(24, 0x3e);
        Put16(26, unit == 512 ? (ushort)3 : (ushort)4);
        Put16(28, 0xfffe);
        Put16(30, unit == 512 ? (ushort)9 : (ushort)12);
        Put16(32, 6);
        Put32(40, unit == 512 ? 0u : 1u);
        Put32(44, 1);
        Put32(48, 1);
        Put32(56, 4096);
        Put32(60, 2);
        Put32(64, 1);
        Put32(68, End);
        file.AsSpan(76, 436).Fill(255);
        Put32(76, 0);
        file.AsSpan(unit, unit).Fill(255);
        Put32(unit, 0xffff_fffd);
        Put32(unit + 4, End);
        Put32(unit + 8, End);
        for (int index = 0; index < rootSectors; index++)
            Put32(unit + 4 * (index + 3), index == rootSectors - 1 ? End : (uint)(index + 4));

        Entry(0, "Root Entry", 5, Free, Free, 1, 3, miniLength);
        Entry(1, documentName, 2, 2, Free, Free, 0, document.Length);
        Entry(2, tableName, 2, Free, Free, Free, (uint)docMiniCount, table.Length);
        file.AsSpan(3 * unit, unit).Fill(255);
        for (int index = 0; index < docMiniCount + tableMiniCount; index++)
            Put32(3 * unit + 4 * index, index == docMiniCount - 1 || index == docMiniCount + tableMiniCount - 1 ? End : (uint)(index + 1));
        document.CopyTo(file, 4 * unit);
        table.CopyTo(file, 4 * unit + docMiniCount * 64);
        return file;

        void Entry(int index, string name, byte type, uint left, uint right, uint child, uint start, int size)
        {
            int offset = 2 * unit + index * 128;
            var label = Encoding.Unicode.GetBytes(name);
            label.CopyTo(file, offset);
            Put16(offset + 64, (ushort)(label.Length + 2));
            file[offset + 66] = type;
            file[offset + 67] = 1;
            Put32(offset + 68, left);
            Put32(offset + 72, right);
            Put32(offset + 76, child);
            Put32(offset + 116, start);
            Put32(offset + 120, (uint)size);
        }
        void Put32(int offset, uint value) => WriteUInt32LittleEndian(file.AsSpan(offset), value);
        void Put16(int offset, ushort value) => WriteUInt16LittleEndian(file.AsSpan(offset), value);
    }
}
