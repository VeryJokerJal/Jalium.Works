using System.Text;
using Jalium.Works.Engine;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Tests;

/// <summary>Generated binary fixtures. No Outlook installation or user data is involved.</summary>
internal static class MailArchiveFixture
{
    internal static readonly byte[] Payload = Enumerable.Range(0, 6400).Select(i => (byte)(i * 17)).ToArray();
    internal static readonly DateTimeOffset Sent = new(2035, 1, 12, 9, 11, 30, TimeSpan.Zero);
    private readonly record struct Property(uint Tag, object Value);

    public static byte[] Msg(bool broken = false, int attachmentMethod = 1, bool missingDate = false,
        string kind = "IPM.Note", byte[]? narrowBody = null, int codePage = 1252)
    {
        var streams = new List<CompoundStream>();
        var properties = new List<Property>
        {
            new(0x340d0003, 0x40000), new(0x001a001f, kind), new(0x0037001f, "年度评审"),
            new(0x0c1a001f, "唐老师"), new(0x5d01001f, "host@example.test"), new(0x1000001f, "附件是会议材料。"),
            new(0x1035001f, "<annual@example.test>"), new(0x10130102, "<p>HTML</p>"u8.ToArray()), new(0x3fde0003, 65001)
        };
        if (narrowBody is not null)
        {
            properties.RemoveAll(p => p.Tag == 0x1000001f);
            properties.Add(new(0x1000001e, narrowBody));
            properties.Add(new(0x3ffd0003, codePage));
        }
        if (!missingDate) properties.Add(new(0x00390040, Sent.ToFileTime()));
        Add("", properties, 2, 1);
        Add("__recip_version1.0_#00000000/", [new(0x0c150003, 1), new(0x3001001f, "同事"), new(0x39fe001f, "a@example.test")]);
        Add("__recip_version1.0_#00000002/", [new(0x0c150003, 2), new(0x3003001f, "cc@example.test")]);
        Add("__attach_version1.0_#00000000/", [new(0x37050003, attachmentMethod), new(0x3707001f, @"..\会议材料.bin"),
            new(0x370e001f, "application/octet-stream"), new(0x37010102, Payload)]);
        return CompoundFileWriter.Write(streams, default);

        void Add(string path, List<Property> values, int people = 0, int attachments = 0)
        {
            int offset = path.Length == 0 ? 32 : 8;
            var buffer = new byte[offset + values.Count * 16];
            if (path.Length == 0)
            {
                I32(buffer, 8, 3); I32(buffer, 12, attachments);
                I32(buffer, 16, people); I32(buffer, 20, attachments);
            }
            foreach (var property in values)
            {
                I32(buffer, offset, property.Tag);
                I32(buffer, offset + 4, 6);
                if (property.Value is int number) I32(buffer, offset + 8, number);
                else if (property.Value is long time) I64(buffer, offset + 8, time);
                else
                {
                    byte[] bytes = property.Value is string text ? Encoding.Unicode.GetBytes(text) : (byte[])property.Value;
                    if (!(broken && property.Tag == 0x37010102))
                        streams.Add(new(path + $"__substg1.0_{property.Tag:X8}", bytes));
                    I32(buffer, offset + 8, bytes.Length + ((ushort)property.Tag switch { 0x1f => 2, 0x1e => 1, _ => 0 }));
                }
                offset += 16;
            }
            streams.Add(new(path + "__properties_version1.0", buffer));
        }
    }

    /// <summary>Unicode v23 NDB pages with three mail nodes, a recipient table, a binary attachment and an XBLOCK.</summary>
    public static byte[] Pst(bool damaged = true, bool protectedStore = false, bool badOffset = false)
    {
        var blocks = new List<(int Id, byte[] Data, bool Corrupt)>();
        var nodes = new List<(int Id, int Body, int Subnodes)>();
        int Add(byte[] bytes, bool inner = false, bool corrupt = false)
        {
            int id = (blocks.Count + 1) * 4 + (inner ? 2 : 0);
            blocks.Add((id, bytes, corrupt));
            return id;
        }

        nodes.Add((0x21, Add(Heap.Properties(new Property(0x67ff0003, protectedStore ? 3 : 0))), 0));
        int recipients = Add(Heap.Recipients());
        int attachment = Add(Heap.Properties(new(0x37050003, 1), new(0x3707001f, "数据.bin"), new(0x37010102, 0x201f)));
        int contents = Add(Payload);
        int children = Add(Subnodes((0x201f, contents, 0)), true);
        var longText = Encoding.Unicode.GetBytes("第一项正文" + new string('壬', 5000));
        int first = Add(longText[..8176]), last = Add(longText[8176..]);
        var xblock = new byte[24]; xblock[0] = 1; xblock[1] = 1; xblock[2] = 2;
        I32(xblock, 4, longText.Length); I64(xblock, 8, first); I64(xblock, 16, last);
        int body = Add(xblock, true);
        int parent = Add(Subnodes((0x692, recipients, 0), (0x2005, attachment, children), (0x201f, body, 0)), true);
        nodes.Add((0x200024, Add(Heap.Properties(new(0x0037001f, "第一项"), new(0x5d01001f, "pst@example.test"),
            new(0x1000001f, 0x201f), new(0x00390040, BitConverter.GetBytes(Sent.ToFileTime())), new(0x0e1b000b, 1))), parent));
        nodes.Add((0x200044, Add(Heap.Properties(new(0x0037001f, "第二项"), new(0x1000001f, "第二项正文")), corrupt: damaged), 0));
        nodes.Add((0x200064, Add(Heap.Properties(new(0x0037001f, "第三项"), new(0x1000001f, "第三项正文"))), 0));

        const int nbt = 0x4200, bbt = 0x4400;
        var data = new byte[0x10000];
        "!BDN"u8.CopyTo(data); I16(data, 8, 0x4d53); I16(data, 10, 23); I16(data, 12, 19);
        data[14] = data[15] = 1;
        I64(data, 184, data.Length); I64(data, 216, 25); I64(data, 224, nbt); I64(data, 232, 28); I64(data, 240, bbt);
        data[248] = 1;
        data.AsSpan(256, 256).Fill(0xff); data[512] = 0x80;
        I32(data, 4, Checksum(data.AsSpan(8, 471))); I32(data, 524, Checksum(data.AsSpan(8, 516)));

        int at = 0x4600, entry = bbt;
        foreach (var (bid, payload, corrupt) in blocks)
        {
            I64(data, entry, bid); I64(data, entry + 8, corrupt && badOffset ? -1 : at); I16(data, entry + 16, payload.Length); I16(data, entry + 18, 2);
            payload.CopyTo(data, at);
            int end = at + ((payload.Length + 79) / 64) * 64;
            I16(data, end - 16, payload.Length); I16(data, end - 14, bid ^ at);
            I32(data, end - 12, Checksum(payload)); I64(data, end - 8, bid);
            if (corrupt) data[at + 8] ^= 1;
            at = end; entry += 24;
        }
        entry = nbt;
        foreach (var (nid, block, sub) in nodes)
        {
            I32(data, entry, nid); I64(data, entry + 8, block); I64(data, entry + 16, sub);
            if (nid != 0x21) I32(data, entry + 24, 0x8022);
            entry += 32;
        }
        Page(bbt, 28, 0x80, blocks.Count, 24);
        Page(nbt, 25, 0x81, nodes.Count, 32);
        return data;

        void Page(int offset, int bid, byte type, int count, int width)
        {
            data[offset + 488] = (byte)count;
            data[offset + 489] = (byte)(488 / width);
            data[offset + 490] = (byte)width;
            data[offset + 496] = data[offset + 497] = type;
            I16(data, offset + 498, offset ^ bid); I64(data, offset + 504, bid);
            I32(data, offset + 500, Checksum(data.AsSpan(offset, 496)));
        }
    }

    private static byte[] Subnodes(params (int Nid, int Data, int Sub)[] entries)
    {
        var data = new byte[8 + 24 * entries.Length];
        data[0] = 2;
        I16(data, 2, entries.Length);
        int at = 8;
        foreach (var (nid, block, sub) in entries)
        {
            I32(data, at, nid); I64(data, at + 8, block); I64(data, at + 16, sub);
            at += 24;
        }
        return data;
    }

    private sealed class Heap
    {
        private readonly List<byte[]> _items = [];
        private int Add(byte[] value) { _items.Add(value); return _items.Count * 32; }

        internal static byte[] Properties(params Property[] properties)
        {
            var heap = new Heap();
            heap.Add([0xb5, 2, 6, 0, 0x40, 0, 0, 0]);
            var entries = new byte[properties.Length * 8];
            heap.Add(entries);
            int at = 0;
            foreach (var prop in properties.OrderBy(p => p.Tag))
            {
                I16(entries, at, (int)(prop.Tag >> 16));
                I16(entries, at + 2, (ushort)prop.Tag);
                int value = prop.Value switch
                {
                    int inline => inline,
                    string text => heap.Add(Encoding.Unicode.GetBytes(text)),
                    byte[] raw => heap.Add(raw),
                    _ => throw new InvalidOperationException()
                };
                I32(entries, at + 4, value);
                at += 8;
            }
            return heap.Finish(0xbc);
        }

        internal static byte[] Recipients()
        {
            var heap = new Heap();
            var tc = new byte[62];
            heap.Add(tc);
            tc[0] = 0x7c; tc[1] = 5;
            I16(tc, 2, 20); I16(tc, 4, 20); I16(tc, 6, 20); I16(tc, 8, 21);
            I32(tc, 10, heap.Add([0xb5, 4, 4, 0, 0x60, 0, 0, 0]));
            heap.Add([1, 0, 0, 0, 0, 0, 0, 0]);
            var row = new byte[21]; I32(tc, 14, heap.Add(row));
            I32(row, 0, 1); I32(row, 4, 8); I32(row, 8, 1);
            I32(row, 12, heap.Add(Encoding.Unicode.GetBytes("林一")));
            I32(row, 16, heap.Add(Encoding.Unicode.GetBytes("team@example.test")));
            row[20] = 0xf8;
            Column(0, 0x0c150003, 2); Column(1, 0x3001001f, 3); Column(2, 0x39fe001f, 4);
            Column(3, 0x67f20003, 0); Column(4, 0x67f30003, 1);
            return heap.Finish(0x7c);

            void Column(int index, int tag, int bit)
            {
                int offset = 22 + index * 8;
                I32(tc, offset, tag); I16(tc, offset + 4, bit * 4);
                tc[offset + 6] = 4; tc[offset + 7] = (byte)bit;
            }
        }

        private byte[] Finish(byte type)
        {
            int map = 12 + _items.Sum(i => i.Length);
            var data = new byte[map + 6 + _items.Count * 2];
            I16(data, 0, map); data[2] = 0xec; data[3] = type;
            I32(data, 4, 32); I16(data, map, _items.Count);
            int pos = 12;
            for (int i = 0; i < _items.Count; i++)
            {
                I16(data, map + 4 + i * 2, pos);
                _items[i].CopyTo(data, pos);
                pos += _items[i].Length;
            }
            I16(data, map + 4 + 2 * _items.Count, pos);
            return data;
        }
    }

    private static uint Checksum(ReadOnlySpan<byte> bytes)
    {
        uint check = 0;
        foreach (byte b in bytes)
        {
            check ^= b;
            for (int i = 0; i < 8; i++) check = (check & 1) != 0 ? 0xedb88320 ^ (check >> 1) : check >> 1;
        }
        return check;
    }

    private static void I16(byte[] bytes, int offset, int value) => WriteUInt16LittleEndian(bytes.AsSpan(offset), (ushort)value);
    private static void I32(byte[] bytes, int offset, long value) => WriteUInt32LittleEndian(bytes.AsSpan(offset), (uint)value);
    private static void I64(byte[] bytes, int offset, long value) => WriteInt64LittleEndian(bytes.AsSpan(offset), value);
}
