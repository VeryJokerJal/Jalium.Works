using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

/// <summary>Writes a compound file with one stream in the root storage.</summary>
internal static class CompoundFileWriter
{
    private const int SectorSize = 512, EntriesPerSector = SectorSize / sizeof(uint), HeaderFatEntries = 109;
    private const int MinimumStreamSize = 4096;
    private const uint Free = 0xffff_ffff, End = 0xffff_fffe, Fat = 0xffff_fffd, Difat = 0xffff_fffc;

    internal static byte[] Write(string name, ReadOnlySpan<byte> contents, CancellationToken token)
    {
        if (name is not { Length: > 0 and <= 31 } || name.Contains('\0'))
            throw new ArgumentException("复合文件的流名称无效。", nameof(name));
        token.ThrowIfCancellationRequested();
        if (contents.Length > DocumentStore.MaximumFileBytes) throw TooLarge();
        int streamLength = Math.Max(MinimumStreamSize, contents.Length);
        int dataSectors = (streamLength + SectorSize - 1) / SectorSize;
        int directory = dataSectors, firstFat = directory + 1;
        int fatSectors = 0, difatSectors = 0;
        for (;;)
        {
            int requiredFat = (firstFat + fatSectors + difatSectors + EntriesPerSector - 1) / EntriesPerSector;
            if (requiredFat == fatSectors) break;
            fatSectors = requiredFat;
            difatSectors = (Math.Max(0, fatSectors - HeaderFatEntries) + EntriesPerSector - 2) / (EntriesPerSector - 1);
        }
        int firstDifat = firstFat + fatSectors;
        int length = (1 + firstDifat + difatSectors) * SectorSize;
        if (length > DocumentStore.MaximumFileBytes) throw TooLarge();

        var bytes = new byte[length];
        var header = bytes.AsSpan(0, SectorSize);
        ReadOnlySpan<byte> signature = [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1];
        signature.CopyTo(header);
        WriteUInt16LittleEndian(header[24..], 0x003e);
        WriteUInt16LittleEndian(header[26..], 3);
        WriteUInt16LittleEndian(header[28..], 0xfffe);
        WriteUInt16LittleEndian(header[30..], 9);
        WriteUInt16LittleEndian(header[32..], 6);
        WriteInt32LittleEndian(header[44..], fatSectors);
        WriteInt32LittleEndian(header[48..], directory);
        WriteInt32LittleEndian(header[56..], MinimumStreamSize);
        WriteUInt32LittleEndian(header[60..], End);
        WriteUInt32LittleEndian(header[68..], difatSectors == 0 ? End : (uint)firstDifat);
        WriteInt32LittleEndian(header[72..], difatSectors);
        WriteFatPointers(header[76..], firstFat, firstDifat);

        contents.CopyTo(bytes.AsSpan(SectorSize));
        var entries = Sector(bytes, directory);
        Entry(entries, "Root Entry", 5, 1, End, 0);
        Entry(entries[128..], name, 2, Free, 0, streamLength);

        var fatTable = bytes.AsSpan((firstFat + 1) * SectorSize, fatSectors * SectorSize);
        fatTable.Fill(0xff);
        for (int index = 0; index < dataSectors; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            WriteUInt32LittleEndian(fatTable[(index * 4)..], index == dataSectors - 1 ? End : (uint)(index + 1));
        }
        WriteUInt32LittleEndian(fatTable[(directory * 4)..], End);
        for (int index = firstFat; index < firstDifat; index++)
            WriteUInt32LittleEndian(fatTable[(index * 4)..], Fat);
        for (int index = 0; index < difatSectors; index++)
        {
            int sectorIndex = firstDifat + index;
            var sector = Sector(bytes, sectorIndex);
            WriteFatPointers(sector[..^4], firstFat + HeaderFatEntries + index * (EntriesPerSector - 1), firstDifat);
            WriteUInt32LittleEndian(sector[^4..], index == difatSectors - 1 ? End : (uint)(sectorIndex + 1));
            WriteUInt32LittleEndian(fatTable[(sectorIndex * 4)..], Difat);
        }
        return bytes;
    }

    private static Span<byte> Sector(byte[] data, int sector) => data.AsSpan((sector + 1) * SectorSize, SectorSize);

    private static void WriteFatPointers(Span<byte> block, int next, int end)
    {
        block.Fill(0xff);
        for (int offset = 0; offset < block.Length && next < end; offset += 4, next++)
            WriteInt32LittleEndian(block[offset..], next);
    }

    private static void Entry(Span<byte> entry, string name, byte type, uint child, uint start, int length)
    {
        int chars = Encoding.Unicode.GetBytes(name, entry[..64]) + 2;
        WriteUInt16LittleEndian(entry[64..], (ushort)chars);
        entry[66] = type;
        entry[67] = 1;
        WriteUInt32LittleEndian(entry[68..], Free);
        WriteUInt32LittleEndian(entry[72..], Free);
        WriteUInt32LittleEndian(entry[76..], child);
        WriteUInt32LittleEndian(entry[116..], start);
        WriteUInt64LittleEndian(entry[120..], (ulong)length);
    }

    private static InvalidDataException TooLarge() => new("旧版 Excel 复合文件超出 96 MB 容量。");
}
