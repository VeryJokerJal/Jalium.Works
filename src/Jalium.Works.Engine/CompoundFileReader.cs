using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

#if WORKS_MAIL_STORAGE
namespace Jalium.Works.Mail.Storage;
#else
namespace Jalium.Works.Engine;
#endif

/// <summary>Reads root streams, with optional bounded traversal of nested Compound File Binary storages.</summary>
internal sealed class CompoundFileReader
{
    private const uint Free = 0xffff_ffff, End = 0xffff_fffe, FatSector = 0xffff_fffd, DifatSector = 0xffff_fffc;
    private const int MiniSectorSize = 64, MiniCutoff = 4096, DirectoryEntrySize = 128;
    private const int MaximumDirectoryEntries = 65_536;
#if WORKS_MAIL_STORAGE
    private const int MaximumBytes = MailMime.MaximumMessageBytes;
#else
    private const int MaximumBytes = DocumentStore.MaximumFileBytes;
#endif
    private static readonly UnicodeEncoding Unicode = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private readonly byte[] _bytes;
    private readonly CancellationToken _token;
    private readonly int _sectorSize, _sectorCount;
    private readonly uint[] _fat;
    private readonly bool[] _occupied;
    private readonly DirectoryEntry _root;
    private readonly uint _firstMiniFat;
    private readonly int _miniFatSectorCount;
    private readonly Dictionary<string, DirectoryEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _streams = new(StringComparer.OrdinalIgnoreCase);
    private uint[]? _miniFat;
    private byte[]? _miniStream;
    private bool[]? _occupiedMiniSectors;

    internal static bool Matches(ReadOnlySpan<byte> header) => header.StartsWith<byte>([0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]);

    internal CompoundFileReader(byte[] bytes, CancellationToken token, bool includeChildren = false)
    {
        _bytes = bytes;
        _token = token;
        if (bytes.Length is < 512 or > MaximumBytes || !Matches(bytes)) throw Invalid("文件头");
        var header = bytes.AsSpan(0, 512);
        ushort version = ReadUInt16LittleEndian(header[26..]);
        _sectorSize = (version, ReadUInt16LittleEndian(header[30..])) switch { (3, 9) => 512, (4, 12) => 4096, _ => 0 };
        if (_sectorSize == 0 || bytes.Length < 3 * _sectorSize || bytes.Length % _sectorSize != 0 ||
            ReadUInt16LittleEndian(header[28..]) != 0xfffe || ReadUInt16LittleEndian(header[32..]) != 6 ||
            ReadUInt32LittleEndian(header[56..]) != MiniCutoff)
            throw Invalid("版本或扇区尺寸");
        _sectorCount = bytes.Length / _sectorSize - 1;
        _occupied = new bool[_sectorCount];
        _fat = ReadFat(header);
        int directoryMaximum = MaximumDirectoryEntries * DirectoryEntrySize / _sectorSize;
        uint declaredDirectorySectors = ReadUInt32LittleEndian(header[40..]);
        if (version == 3 && declaredDirectorySectors != 0 || version == 4 && (declaredDirectorySectors == 0 || declaredDirectorySectors > directoryMaximum))
            throw Invalid("目录大小");
        var directory = ChainWithData(ReadUInt32LittleEndian(header[48..]), directoryMaximum);
        if (directory.Length == 0 || version == 4 && directory.Length / _sectorSize != declaredDirectorySectors)
            throw Invalid("目录链");
        _root = ReadEntry(directory.AsSpan(0, DirectoryEntrySize), version);
        if (_root.Type != 5) throw Invalid("根目录");
        IndexEntries(directory, version, includeChildren);
        _firstMiniFat = ReadUInt32LittleEndian(header[60..]);
        uint miniSectors = ReadUInt32LittleEndian(header[64..]);
        if (miniSectors > _sectorCount || miniSectors > 8 * 1024 * 1024 / _sectorSize)
            throw Invalid("小扇区分配表大小");
        _miniFatSectorCount = (int)miniSectors;
    }

    internal bool Contains(string name) => _entries.ContainsKey(name);
    internal bool HasChildren(string name) => _entries.TryGetValue(name, out var entry) &&
        entry.Type == 1 && entry.Child != Free;
    internal IEnumerable<string> Storages => _entries.Where(pair => pair.Value.Type == 1).Select(pair => pair.Key);

    internal byte[]? Stream(string name, int maximumBytes)
    {
        if (!_entries.TryGetValue(name, out var entry) || entry.Type != 2) return null;
        if (entry.Size > (ulong)maximumBytes) throw Invalid($"流 {entry.Name} 超出容量");
        if (_streams.TryGetValue(name, out var cached)) return cached;
        byte[] result = (int)entry.Size switch
        {
            0 => [],
            < MiniCutoff => ReadMiniStream(entry.Start, (int)entry.Size),
            var size => CopyChain(entry.Start, size, _sectorSize, _fat, _occupied, _bytes.AsMemory(_sectorSize))
        };
        _streams.Add(name, result);
        return result;
    }

    private uint[] ReadFat(ReadOnlySpan<byte> header)
    {
        uint count = ReadUInt32LittleEndian(header[44..]), extra = ReadUInt32LittleEndian(header[72..]);
        int slots = _sectorSize / sizeof(uint);
        if (count == 0 || count > _sectorCount || extra > _sectorCount || (long)count * slots < _sectorCount ||
            (long)count > 109 + (long)extra * (slots - 1))
            throw Invalid("分配表大小");
        var fatIds = new List<uint>((int)count);
        var difatIds = new List<uint>((int)extra);
        AddFatIds(header[76..]);
        uint next = ReadUInt32LittleEndian(header[68..]);
        for (int index = 0; index < extra; index++)
        {
            _token.ThrowIfCancellationRequested();
            Claim(next, _occupied);
            difatIds.Add(next);
            var sector = Sector(next);
            AddFatIds(sector[..^4]);
            next = ReadUInt32LittleEndian(sector[^4..]);
        }
        if (fatIds.Count != count || next != End && !(extra == 0 && next == Free))
            throw Invalid("分配表链");
        var result = new uint[fatIds.Count * slots];
        for (int index = 0; index < fatIds.Count; index++)
            ReadSectorIds(Sector(fatIds[index]), result.AsSpan(index * slots, slots));
        // Some PowerPoint 97 producers marked FAT sectors as end-of-chain. The DIFAT already owns them.
        if (fatIds.Any(id => result[id] is not (FatSector or End)) || difatIds.Any(id => result[id] != DifatSector))
            throw Invalid("分配表扇区标记");
        return result;

        void AddFatIds(ReadOnlySpan<byte> entries)
        {
            for (int offset = 0; offset < entries.Length; offset += 4)
            {
                uint id = ReadUInt32LittleEndian(entries[offset..]);
                if (id == Free) continue;
                if (fatIds.Count == count) throw Invalid("分配表扇区数量");
                Claim(id, _occupied);
                fatIds.Add(id);
            }
        }
    }

    private void IndexEntries(byte[] directory, ushort version, bool includeChildren)
    {
        var remaining = new Stack<(uint Index, string Path, int Depth)>();
        var visited = new HashSet<uint>();
        remaining.Push((_root.Child, "", 0));
        while (remaining.TryPop(out var item))
        {
            _token.ThrowIfCancellationRequested();
            var (index, path, depth) = item;
            if (index == Free) continue;
            if (index == 0 || index >= directory.Length / DirectoryEntrySize || !visited.Add(index))
                throw Invalid("目录项关系");
            var entry = ReadEntry(directory.AsSpan((int)index * DirectoryEntrySize, DirectoryEntrySize), version);
            string name = path + entry.Name;
            if (entry.Type is not (1 or 2) || includeChildren && entry.Name.Contains('/') || !_entries.TryAdd(name, entry))
                throw Invalid("目录项类型或重复名称");
            remaining.Push((entry.Right, path, depth));
            remaining.Push((entry.Left, path, depth));
            if (includeChildren && entry.Type == 1 && entry.Child != Free)
            {
                if (depth >= 12) throw Invalid("目录嵌套层数");
                remaining.Push((entry.Child, name + "/", depth + 1));
            }
        }
    }

    private static DirectoryEntry ReadEntry(ReadOnlySpan<byte> data, ushort version)
    {
        ushort length = ReadUInt16LittleEndian(data[64..]);
        if (length is < 4 or > 64 || length % 2 != 0 || ReadUInt16LittleEndian(data[(length - 2)..]) != 0)
            throw Invalid("目录项名称长度");
        string name;
        try { name = Unicode.GetString(data[..(length - 2)]); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Office 二进制容器中的目录项名称无效。", ex); }
        if (name.Contains('\0')) throw Invalid("目录项名称");
        ulong size = version == 3 ? ReadUInt32LittleEndian(data[120..]) : ReadUInt64LittleEndian(data[120..]);
        return new(name, data[66], ReadUInt32LittleEndian(data[68..]), ReadUInt32LittleEndian(data[72..]),
            ReadUInt32LittleEndian(data[76..]), ReadUInt32LittleEndian(data[116..]), size);
    }

    private byte[] ChainWithData(uint start, int maximumSectors)
    {
        var sectors = Chain(start, _fat, _occupied, maximumSectors);
        var result = GC.AllocateUninitializedArray<byte>(sectors.Count * _sectorSize);
        for (int index = 0; index < sectors.Count; index++)
            Sector(sectors[index]).CopyTo(result.AsSpan(index * _sectorSize, _sectorSize));
        return result;
    }

    private byte[] ReadMiniStream(uint start, int size)
    {
        if (_miniStream is null)
        {
            if (_miniFatSectorCount == 0 || _root.Size == 0 || _root.Size > (ulong)_bytes.Length)
                throw Invalid("小流缺少分配区");
            byte[] index = ChainWithData(_firstMiniFat, _miniFatSectorCount);
            if (index.Length != _miniFatSectorCount * _sectorSize) throw Invalid("小扇区分配表链");
            _miniFat = new uint[index.Length / sizeof(uint)];
            ReadSectorIds(index, _miniFat);
            _miniStream = CopyChain(_root.Start, (int)_root.Size, _sectorSize, _fat, _occupied, _bytes.AsMemory(_sectorSize));
            int miniCount = (_miniStream.Length + MiniSectorSize - 1) / MiniSectorSize;
            if (miniCount > _miniFat.Length) throw Invalid("小扇区数量");
            _occupiedMiniSectors = new bool[miniCount];
        }
        return CopyChain(start, size, MiniSectorSize, _miniFat!, _occupiedMiniSectors!, _miniStream);
    }

    private byte[] CopyChain(uint start, int length, int unit, uint[] nextSector, bool[] occupied, ReadOnlyMemory<byte> area)
    {
        var sectors = Chain(start, nextSector, occupied, occupied.Length);
        if ((long)sectors.Count * unit < length) throw Invalid("流扇区链过短");
        var result = GC.AllocateUninitializedArray<byte>(length);
        int offset = 0;
        foreach (uint sector in sectors)
        {
            if (offset == result.Length) break;
            int count = Math.Min(unit, result.Length - offset);
            int position = checked((int)sector * unit);
            if (position > area.Length - count) throw Invalid("流扇区越界");
            area.Span.Slice(position, count).CopyTo(result.AsSpan(offset));
            offset += count;
        }
        return result;
    }

    private List<uint> Chain(uint start, uint[] table, bool[] occupied, int limit)
    {
        var sectors = new List<uint>();
        for (uint sector = start; sector != End; sector = table[sector])
        {
            _token.ThrowIfCancellationRequested();
            if (sector >= table.Length || sectors.Count >= limit) throw Invalid("流扇区链越界");
            Claim(sector, occupied);
            sectors.Add(sector);
        }
        return sectors;
    }

    private static void Claim(uint id, bool[] occupied)
    {
        if (id >= occupied.Length || occupied[id]) throw Invalid("扇区循环或重叠");
        occupied[id] = true;
    }

    private ReadOnlySpan<byte> Sector(uint id) => _bytes.AsSpan(((int)id + 1) * _sectorSize, _sectorSize);

    private static void ReadSectorIds(ReadOnlySpan<byte> source, Span<uint> destination)
    {
        for (int index = 0; index < destination.Length; index++)
            destination[index] = ReadUInt32LittleEndian(source[(index * sizeof(uint))..]);
    }

    private static InvalidDataException Invalid(string section) => new($"Office 二进制容器的{section}无效。");
    private sealed record DirectoryEntry(string Name, byte Type, uint Left, uint Right, uint Child, uint Start, ulong Size);
}
