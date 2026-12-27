using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Mail;

/// <summary>Bounded read-only MS-PST Unicode v23 NDB. No decryption, store repair or orphan-block recovery.</summary>
internal sealed partial class MailPst
{
    private const int PageSize = 512, MaximumBlock = 8176, MaxIndexEntries = 131072;
    private readonly record struct Block(long Offset, int Length);
    private readonly record struct Node(ulong Data, ulong Subnodes);
    private readonly Dictionary<ulong, Block> _blocks = [];
    private readonly Dictionary<uint, Node> _messages = [];
    private readonly HashSet<long> _pages = [];
    private readonly Stream _file;
    private readonly CancellationToken _token;
    private long _readBudget = 1024L * 1024 * 1024;
    private int _messageBudget;
    private Node? _store;

    internal IEnumerable<uint> MessageIds => _messages.Keys.Order();

    internal MailPst(Stream file, CancellationToken token)
    {
        _file = file;
        _token = token;
        var header = ReadAt(0, 564).AsSpan();
        if (!header.StartsWith("!BDN"u8) || U16(header, 8) != 0x4d53) throw Broken("文件标识");
        if (U16(header, 10) != 23 || header[513] != 0)
            throw new NotSupportedException("仅支持未加密且未编码的 Unicode v23 PST。其他版本请从原应用导出为 EML。");
        if (header[512] != 0x80 || U64(header, 184) != (ulong)file.Length ||
            U32(header, 4) != Crc(header.Slice(8, 471)) || U32(header, 524) != Crc(header.Slice(8, 516)))
            throw Broken("文件头或校验值");
        ReadPage(0x80, U64(header, 232), U64(header, 240), null);
        ReadPage(0x81, U64(header, 216), U64(header, 224), null);
        if (_store is not { } store) throw Broken("邮件存储节点");
        _messageBudget = 8 * 1024 * 1024;
        var properties = new Heap(this, store, 0xbc).Properties();
        if (properties.Number(0x67FF) is not (null or 0))
            throw new NotSupportedException("不导入受密码保护的 PST，请在原应用中导出邮件。");
    }

    private void ReadPage(byte type, ulong bid, ulong offset, int? expectedLevel)
    {
        if (offset < 1024 || offset > (ulong)(_file.Length - PageSize) || offset % PageSize != 0 ||
            _pages.Count >= 16384 || !_pages.Add((long)offset)) throw Broken("索引页引用");
        var page = ReadAt((long)offset, PageSize).AsSpan();
        int count = page[488], capacity = page[489], size = page[490], level = page[491];
        if (page[496] != type || page[497] != type || U64(page, 504) != bid ||
            U16(page, 498) != Signature(offset, bid) || U32(page, 500) != Crc(page[..496]) ||
            level > 12 || expectedLevel is not null && level != expectedLevel ||
            count > capacity || size != (level == 0 && type == 0x81 ? 32 : 24) || capacity * size > 488)
            throw Broken("索引页格式或校验值");
        for (int i = 0; i < count; i++)
        {
            var entry = page.Slice(i * size, size);
            if (level != 0) ReadPage(type, U64(entry, 8), U64(entry, 16), level - 1);
            else if (type == 0x80)
            {
                ulong index = U64(entry, 0) & ~1UL;
                int length = U16(entry, 16);
                ulong at = U64(entry, 8);
                if (_blocks.Count >= MaxIndexEntries || !_blocks.TryAdd(index, new(at > long.MaxValue ? -1 : (long)at, length)))
                    throw Broken("数据块索引");
            }
            else
            {
                uint nid = U32(entry, 0);
                if (nid == 0x21)
                {
                    if (_store is not null) throw Broken("重复的存储节点");
                    _store = new(U64(entry, 8), U64(entry, 16));
                    continue;
                }
                if ((nid & 31) != 4) continue;
                if (_messages.Count >= MaxIndexEntries || !_messages.TryAdd(nid, new(U64(entry, 8), U64(entry, 16))))
                    throw Broken("邮件节点索引");
            }
        }
    }

    private byte[] BlockData(ulong bid)
    {
        bid &= ~1UL;
        if (bid == 0 || !_blocks.TryGetValue(bid, out var entry) || entry.Length is <= 0 or > MaximumBlock ||
            entry.Offset < 1024 || entry.Offset % 64 != 0) throw Broken("数据块地址或尺寸");
        int length = (entry.Length + 16 + 63) & ~63;
        if ((_messageBudget -= length) < 0) throw new NotSupportedException("单封 PST 邮件读取超过 64 MB。");
        var buffer = ReadAt(entry.Offset, length);
        var trailer = buffer.AsSpan(length - 16);
        var data = buffer.AsSpan(0, entry.Length);
        if (U16(trailer, 0) != data.Length || (U64(trailer, 8) & ~1UL) != bid ||
            U16(trailer, 2) != Signature((ulong)entry.Offset, bid) || U32(trailer, 4) != Crc(data))
            throw Broken("邮件数据块校验值");
        return data.ToArray();
    }

    private List<byte[]> DataBlocks(ulong bid, int limit)
    {
        var pages = new List<byte[]>();
        int used = 0;
        Append(bid, null);
        return pages;

        void Append(ulong current, int? expected)
        {
            var data = BlockData(current);
            if ((current & 2) == 0)
            {
                if (expected > 0) throw Broken("数据块层级");
                used = checked(used + data.Length);
                if (used > limit || pages.Count >= 8192) throw new NotSupportedException("PST 属性数据超出容量。");
                pages.Add(data);
                return;
            }
            if (data.Length < 8 || data[0] != 1 || data[1] is < 1 or > 2 || expected is not null && data[1] != expected ||
                U16(data, 2) == 0 || U16(data, 2) * 8 + 8 != data.Length) throw Broken("扩展数据块");
            int before = used;
            for (int i = 8; i < data.Length; i += 8) Append(U64(data, i), data[1] - 1);
            if ((expected is null || U32(data, 4) != 0) && U32(data, 4) != used - before) throw Broken("扩展数据总长度");
        }
    }

    private Dictionary<uint, Node> Subnodes(ulong bid)
    {
        var result = new Dictionary<uint, Node>();
        if (bid != 0) Add(bid, false);
        return result;

        void Add(ulong id, bool leaf)
        {
            var data = BlockData(id);
            if ((id & 2) == 0 || data.Length < 8 || data[0] != 2 || data[1] > (leaf ? 0 : 1) || U16(data, 2) == 0)
                throw Broken("子节点块");
            int size = data[1] == 0 ? 24 : 16;
            if (data.Length != U16(data, 2) * size + 8) throw Broken("子节点表长度");
            for (int at = 8; at < data.Length; at += size)
            {
                if (data[1] != 0) Add(U64(data, at + 8), true);
                else if (result.Count >= 4096 || !result.TryAdd(U32(data, at), new(U64(data, at + 8), U64(data, at + 16))))
                    throw Broken("子节点编号或数量");
            }
        }
    }

    private byte[] ReadAt(long offset, int length)
    {
        _token.ThrowIfCancellationRequested();
        if ((_readBudget -= length) < 0) throw new NotSupportedException("PST 累计读取量超过 1 GB。");
        if (offset < 0 || offset > _file.Length - length) throw Broken("偏移量");
        var bytes = new byte[length];
        _file.Position = offset;
        _file.ReadExactly(bytes);
        return bytes;
    }

    private static ushort Signature(ulong offset, ulong bid)
    {
        uint signature = (uint)(offset ^ bid);
        return (ushort)(signature ^ signature >> 16);
    }

    private static readonly uint[] CrcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) == 0 ? 0 : 0xedb88320u);
            table[i] = value;
        }
        return table;
    }

    // MS-PST uses the raw CRC-32 accumulator, initialized to zero and without a final complement.
    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint value = 0;
        foreach (byte item in data) value = CrcTable[(byte)(value ^ item)] ^ (value >> 8);
        return value;
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) => offset >= 0 && offset <= data.Length - 2
        ? ReadUInt16LittleEndian(data[offset..]) : throw Broken("字段范围");
    private static uint U32(ReadOnlySpan<byte> data, int offset) => offset >= 0 && offset <= data.Length - 4
        ? ReadUInt32LittleEndian(data[offset..]) : throw Broken("字段范围");
    private static ulong U64(ReadOnlySpan<byte> data, int offset) => offset >= 0 && offset <= data.Length - 8
        ? ReadUInt64LittleEndian(data[offset..]) : throw Broken("字段范围");

    private static InvalidDataException Broken(string section) => new($"PST {section}无效。");
}
