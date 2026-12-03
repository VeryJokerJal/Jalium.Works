using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

internal readonly record struct CompoundStream(string Path, ReadOnlyMemory<byte> Data);

/// <summary>Writes a version 3 compound file, including mini streams and nested storages.</summary>
internal static class CompoundFileWriter
{
    private const int SectorSize = 512, MiniSize = 64, MiniCutoff = 4096, DirectoryEntrySize = 128;
    private const int EntriesPerSector = SectorSize / sizeof(uint), HeaderFatEntries = 109;
    private const uint Free = 0xffff_ffff, End = 0xffff_fffe, Fat = 0xffff_fffd, Difat = 0xffff_fffc;

    internal static byte[] Write(string name, ReadOnlyMemory<byte> contents, CancellationToken token)
    {
        if (contents.Length >= MiniCutoff) return Write([new(name, contents)], token);
        // The legacy workbook writer uses a normal FAT stream even for small worksheets.
        var padded = new byte[MiniCutoff];
        contents.CopyTo(padded);
        return Write([new(name, padded)], token);
    }

    internal static byte[] Write(IReadOnlyList<CompoundStream> streams, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var nodes = Entries(streams);
        var root = nodes[0];
        int sectors = 0, miniSectors = 0;
        foreach (var entry in nodes)
        {
            if (entry.Type != 2 || entry.Data.IsEmpty) continue;
            if (entry.Data.Length >= MiniCutoff)
            {
                entry.First = (uint)sectors;
                sectors = checked(sectors + Units(entry.Data.Length, SectorSize));
            }
            else
            {
                entry.First = (uint)miniSectors;
                miniSectors += Units(entry.Data.Length, MiniSize);
            }
        }
        int miniStreamSize = miniSectors * MiniSize;
        int miniStreamSectors = Units(miniStreamSize, SectorSize);
        int directory = sectors + miniStreamSectors;
        int dirSectors = Units(nodes.Count * DirectoryEntrySize, SectorSize);
        int firstMiniFat = directory + dirSectors;
        int miniFatSectors = Units(miniSectors * sizeof(uint), SectorSize);
        int firstFat = firstMiniFat + miniFatSectors;
        int fatSectors = 0, difatSectors = 0;
        for (;;)
        {
            int requiredFat = Units(firstFat + fatSectors + difatSectors, EntriesPerSector);
            if (requiredFat == fatSectors) break;
            fatSectors = requiredFat;
            difatSectors = Units(Math.Max(0, fatSectors - HeaderFatEntries), EntriesPerSector - 1);
        }
        int firstDifat = firstFat + fatSectors;
        long length = (1L + firstDifat + difatSectors) * SectorSize;
        if (length > DocumentStore.MaximumFileBytes) throw TooLarge();
        if (miniStreamSectors != 0) root.First = (uint)sectors;
        root.Size = miniStreamSize;

        var bytes = new byte[(int)length];
        WriteHeader(bytes, directory, firstMiniFat, miniFatSectors, firstFat, fatSectors, difatSectors);
        var entries = Sector(bytes, directory, dirSectors);
        var fat = Sector(bytes, firstFat, fatSectors);
        var miniFat = Sector(bytes, firstMiniFat, miniFatSectors);
        fat.Fill(0xff);
        miniFat.Fill(0xff);

        foreach (var entry in nodes)
        {
            token.ThrowIfCancellationRequested();
            WriteEntry(entries.Slice(entry.Index * DirectoryEntrySize, DirectoryEntrySize), entry);
            if (entry.Type != 2 || entry.Data.IsEmpty) continue;
            int start = (int)entry.First;
            if (entry.Size >= MiniCutoff)
            {
                entry.Data.Span.CopyTo(bytes.AsSpan((start + 1) * SectorSize));
                Chain(fat, start, Units(entry.Size, SectorSize));
            }
            else
            {
                entry.Data.Span.CopyTo(bytes.AsSpan((sectors + 1) * SectorSize + start * MiniSize));
                Chain(miniFat, start, Units(entry.Size, MiniSize));
            }
        }

        Chain(fat, sectors, miniStreamSectors);
        Chain(fat, directory, dirSectors);
        Chain(fat, firstMiniFat, miniFatSectors);
        for (int index = firstFat; index < firstDifat; index++)
            WriteUInt32LittleEndian(fat[(index * 4)..], Fat);
        for (int index = 0; index < difatSectors; index++)
        {
            int number = firstDifat + index;
            var sector = Sector(bytes, number, 1);
            WriteFatPointers(sector[..^4], firstFat + HeaderFatEntries + index * (EntriesPerSector - 1), firstDifat);
            WriteUInt32LittleEndian(sector[^4..], index == difatSectors - 1 ? End : (uint)(number + 1));
            WriteUInt32LittleEndian(fat[(number * 4)..], Difat);
        }
        return bytes;
    }

    private static List<DirectoryEntry> Entries(IReadOnlyList<CompoundStream> streams)
    {
        var root = new DirectoryEntry("Root Entry", 5, 0);
        List<DirectoryEntry> nodes = [root];
        long contentSize = 0;
        foreach (var stream in streams)
        {
            if ((contentSize += stream.Data.Length) > DocumentStore.MaximumFileBytes) throw TooLarge();
            var parent = root;
            string[] names = stream.Path.Split('/');
            if (names.Length > 16) throw new ArgumentException("复合文件的存储路径无效。", nameof(streams));
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                if (name is not { Length: > 0 and <= 31 } || name.Contains('\0') || nodes.Count >= 4096)
                    throw new ArgumentException("复合文件的目录无效。", nameof(streams));
                bool final = i == names.Length - 1;
                if (!parent.Children.TryGetValue(name, out var item))
                {
                    item = new DirectoryEntry(name, final ? (byte)2 : (byte)1, nodes.Count);
                    parent.Children.Add(name, item);
                    nodes.Add(item);
                    if (final)
                    {
                        item.Data = stream.Data;
                        item.Size = stream.Data.Length;
                    }
                }
                else if (final || item.Type != 1)
                    throw new ArgumentException("复合文件的目录项重复。", nameof(streams));
                parent = item;
            }
        }
        foreach (var node in nodes)
        {
            if (node.Children.Count == 0) continue;
            var children = node.Children.Values.OrderBy(child => child.Name.Length)
                .ThenBy(child => child.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            int redLevel = 0;
            for (int remaining = children.Length - 1; remaining >= 0; remaining = remaining / 2 - 1) redLevel++;
            node.Child = LinkChildren(children, 0, children.Length - 1, depth: 0, redLevel);
        }
        return nodes;
    }

    private static uint LinkChildren(DirectoryEntry[] children, int first, int last, int depth, int redLevel)
    {
        if (first > last) return Free;
        int middle = first + (last - first) / 2;
        var entry = children[middle];
        entry.Red = depth == redLevel;
        entry.Left = LinkChildren(children, first, middle - 1, depth + 1, redLevel);
        entry.Right = LinkChildren(children, middle + 1, last, depth + 1, redLevel);
        return (uint)entry.Index;
    }

    private static void WriteHeader(Span<byte> header, int directory, int firstMiniFat, int miniFatSectors,
        int firstFat, int fatSectors, int difatSectors)
    {
        ReadOnlySpan<byte> signature = [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1];
        signature.CopyTo(header);
        WriteUInt16LittleEndian(header[24..], 0x003e);
        WriteUInt16LittleEndian(header[26..], 3);
        WriteUInt16LittleEndian(header[28..], 0xfffe);
        WriteUInt16LittleEndian(header[30..], 9);
        WriteUInt16LittleEndian(header[32..], 6);
        WriteInt32LittleEndian(header[44..], fatSectors);
        WriteInt32LittleEndian(header[48..], directory);
        WriteInt32LittleEndian(header[56..], MiniCutoff);
        WriteUInt32LittleEndian(header[60..], miniFatSectors == 0 ? End : (uint)firstMiniFat);
        WriteInt32LittleEndian(header[64..], miniFatSectors);
        WriteUInt32LittleEndian(header[68..], difatSectors == 0 ? End : (uint)(firstFat + fatSectors));
        WriteInt32LittleEndian(header[72..], difatSectors);
        WriteFatPointers(header[76..SectorSize], firstFat, firstFat + fatSectors);
    }

    private static int Units(int bytes, int size) => (bytes + size - 1) / size;
    private static Span<byte> Sector(byte[] data, int sector, int count) => data.AsSpan((sector + 1) * SectorSize, count * SectorSize);

    private static void Chain(Span<byte> table, int start, int count)
    {
        for (int index = 0; index < count; index++)
            WriteUInt32LittleEndian(table[((start + index) * 4)..], index == count - 1 ? End : (uint)(start + index + 1));
    }

    private static void WriteFatPointers(Span<byte> block, int next, int end)
    {
        block.Fill(0xff);
        for (int offset = 0; offset < block.Length && next < end; offset += 4, next++)
            WriteInt32LittleEndian(block[offset..], next);
    }

    private static void WriteEntry(Span<byte> target, DirectoryEntry entry)
    {
        int chars = Encoding.Unicode.GetBytes(entry.Name, target[..64]) + 2;
        WriteUInt16LittleEndian(target[64..], (ushort)chars);
        target[66] = entry.Type;
        target[67] = entry.Red ? (byte)0 : (byte)1;
        WriteUInt32LittleEndian(target[68..], entry.Left);
        WriteUInt32LittleEndian(target[72..], entry.Right);
        WriteUInt32LittleEndian(target[76..], entry.Child);
        WriteUInt32LittleEndian(target[116..], entry.Type == 1 ? 0 : entry.First);
        WriteUInt64LittleEndian(target[120..], (ulong)entry.Size);
    }

    private static InvalidDataException TooLarge() => new("Office 复合文件超过 96 MB 写入预算。");

    private sealed class DirectoryEntry(string name, byte type, int index)
    {
        internal string Name { get; } = name;
        internal byte Type { get; } = type;
        internal int Index { get; } = index;
        internal int Size { get; set; }
        internal uint First { get; set; } = End;
        internal uint Left { get; set; } = Free;
        internal uint Right { get; set; } = Free;
        internal uint Child { get; set; } = Free;
        internal bool Red { get; set; }
        internal ReadOnlyMemory<byte> Data { get; set; }
        internal Dictionary<string, DirectoryEntry> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
