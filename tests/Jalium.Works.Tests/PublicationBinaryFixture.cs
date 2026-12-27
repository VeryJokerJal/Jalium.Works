using System.Text;
using Jalium.Works.Engine;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Tests;

// Independent, invented values. No Publisher files or Office installation needed by the test suite.
internal static class PublicationBinaryFixture
{
    internal const string Title = "远山与海 · 0042";
    internal const string Private = "未发布的草稿段落";
    internal enum Layout { Normal, Group, Linked, Broken, Wrap, Table, Overlap, PreviewOnly }
    internal enum Picture { Png, Wmf, Unsupported, Corrupt }
    internal static byte[] Build(Picture picture = Picture.Png, int version = 0x2c,
        Action<byte[]>? alterQuill = null, Action<byte[]>? alterLayout = null, Action<byte[]>? alterSummary = null,
        bool protectedFile = false, bool active = false, string text = Title, Layout layout = Layout.Normal)
    {
        byte[] quill = Quill(text, Private, layout is Layout.Table or Layout.Overlap);
        byte[] contents = Contents(version, layout);
        byte[] summary = Summary();
        alterQuill?.Invoke(quill);
        alterLayout?.Invoke(contents);
        alterSummary?.Invoke(summary);
        var entries = new List<CompoundStream>
        {
            new("Contents", contents),
            new("Quill/QuillSub/CONTENTS", quill),
            new("Escher/EscherStm", Drawing(layout)),
            new("Escher/EscherDelayStm", Blip(picture)),
            new("\u0005SummaryInformation", summary)
        };
        if (protectedFile) entries.Add(new("EncryptionInfo", new byte[8]));
        if (active) entries.Add(new("VBA/Project", "inert test data"u8.ToArray()));
        return CompoundFileWriter.Write(entries, default);
    }

    private static byte[] Quill(string first, string second, bool table)
    {
        const string header = "四季\r展期";
        const string dates = header + "\r春分\r0042\r";
        int count = table ? 3 : 2;
        var entries = new List<(string Name, string Type, byte[] Data)>
        {
            ("TEXT", "TEXT", Encoding.Unicode.GetBytes(first + second + (table ? dates : ""))),
            ("STRS", "PLC ", [.. Int(count), .. Int(8), .. Int(255), .. Int(first.Length), .. Int(second.Length),
                .. table ? Int(dates.Length) : Array.Empty<byte>()]),
            ("SYID", "SYID", [.. Int(30), .. Int(count), .. Int(12), .. Int(30), .. table ? Int(40) : Array.Empty<byte>()])
        };
        if (table) entries.Add(("TCD ", "PLC ", [.. Int(2), .. Int(0), .. Int(0xff00),
            .. Int(header.Length), .. Int(header.Length + 3), .. Int(dates.Length)]));
        var buffer = new byte[512 + entries.Sum(item => item.Data.Length)];
        "CHNKINK "u8.CopyTo(buffer);
        WriteUInt16LittleEndian(buffer.AsSpan(24), 504);
        WriteUInt16LittleEndian(buffer.AsSpan(26), (ushort)entries.Count);
        WriteInt32LittleEndian(buffer.AsSpan(28), -1);
        int offset = 512, cursor = 32;
        foreach (var item in entries)
        {
            buffer[cursor] = 24;
            if (item.Name == "TCD ") buffer[cursor + 6] = 2;
            Encoding.ASCII.GetBytes(item.Name).CopyTo(buffer, cursor + 2);
            Encoding.ASCII.GetBytes(item.Type).CopyTo(buffer, cursor + 12);
            WriteInt32LittleEndian(buffer.AsSpan(cursor + 16), offset);
            WriteInt32LittleEndian(buffer.AsSpan(cursor + 20), item.Data.Length);
            item.Data.CopyTo(buffer, offset);
            offset += item.Data.Length;
            cursor += 24;
        }
        return buffer;
    }

    private static byte[] Int(int value)
    {
        var bytes = new byte[4];
        WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] Container(params byte[][] entries) =>
        [.. Int(4 + entries.Sum(e => e.Length)), .. entries.SelectMany(item => item)];
    private static byte[] Scalar(byte id, int value, byte type = 0x20) => [id, type, .. Int(value)];
    private static byte[] Body(byte id, byte type, params byte[][] entries) => [id, type, .. Container(entries)];

    private static byte[] Contents(int version, Layout layout)
    {
        var body = new List<byte>(new byte[44]);
        var pointers = new List<byte[]> { new byte[] { 0, 0x78 } };
        void Add(int type, int parent, byte[] chunk)
        {
            pointers.Add(Body(0, 0x88, Scalar(2, type), Scalar(4, body.Count, 0xb8), Scalar(5, parent, 0x68)));
            body.AddRange(chunk);
        }
        Add(0x44, 0, Container(Body(2, 0xa0, Scalar(0, 2, 0x70)),
            Body(0x12, 0x88, Scalar(1, 120 * 36000), Scalar(2, 160 * 36000))));
        bool linked = layout is Layout.Linked or Layout.Broken;
        int[] ids = layout == Layout.Group ? [7, 4, 5, 6] : linked ? [3, 7, 4, 5, 6] : [3, 4, 5, 6];
        Add(0x43, 1, Container(Body(2, 0xa0, [.. ids.Select(id => Scalar(0, id, 0x70))]),
            [6, 0x28, .. Int(1), .. Int(0)]));
        Add(1, layout == Layout.Group ? 7 : 2, linked
            ? Container(Scalar(0x27, 12), Scalar(0x37, 7)) : Container(Scalar(0x27, 12)));
        Add(1, 2, Container());
        bool table = layout is Layout.Table or Layout.Overlap;
        byte[] Size(int value) => Body(0, 0x88, Scalar(2, value * 36000));
        Add(0x10, 2, table
            ? Container(Scalar(0x27, 40), Scalar(0x66, 2), Scalar(0x67, 2), Scalar(0x6b, 7, 0x70),
                Body(0x6d, 0x90, Size(60), Size(40), Size(15), Size(10))) : Container());
        Add(1, 2, Container(Scalar(0x27, 30)));
        if (table)
        {
            int last = layout == Layout.Overlap ? 0 : 1;
            Add(0x63, 5, Container(Scalar(1, 3), Body(2, 0xa0, Body(0, 0x88, Scalar(4, 1)),
                Body(0, 0x88, Scalar(1, 1), Scalar(2, 1)),
                Body(0, 0x88, Scalar(1, 1), Scalar(2, 1), Scalar(3, last), Scalar(4, last)))));
        }
        if (linked) Add(1, 2, Container(Scalar(0x27, 12), Scalar(0x36, layout == Layout.Linked ? 3 : 7)));
        if (layout == Layout.Group) Add(0x30, 2, Container(Body(0x15, 0xa0, Scalar(0, 3, 0x70))));
        int trailer = body.Count;
        body.AddRange(Container(Body(3, 0x90, [.. pointers])));
        var result = body.ToArray();
        WriteInt32LittleEndian(result, 0xace8 | version << 16);
        WriteInt32LittleEndian(result.AsSpan(8), result.Length);
        WriteInt32LittleEndian(result.AsSpan(26), trailer);
        return result;
    }

    private static byte[] Record(ushort type, int options, params byte[][] parts)
    {
        byte[] data = [.. parts.SelectMany(part => part)];
        return [.. Int(options | type << 16), .. Int(data.Length), .. data];
    }

    private static byte[] Drawing(Layout layout)
    {
        byte[] Anchor(int id, bool picture)
        {
            if (layout == Layout.Group && id == 3) return Record(0xf00f, 0, Int(10), Int(15), Int(90), Int(65));
            var (left, top, right, bottom) = (layout, id) switch
            {
                (Layout.Table or Layout.Overlap, 5) => (-50, -44, 50, -19),
                (Layout.Table or Layout.Overlap, 4) => (-50, -10, 50, 60),
                (Layout.Wrap, 3) => (-50, -65, 50, 65),
                (Layout.Wrap, 4) => (0, -40, 50, 0),
                (Layout.Linked or Layout.Broken, 3) => (-50, -65, -4, -35),
                (Layout.Linked or Layout.Broken, 7) => (4, -65, 50, -35),
                _ => (-50, picture ? -30 : -65, 50, picture ? 60 : -46)
            };
            return Record(0xf010, 21 * 16, Container(Scalar(1, left * 36000), Scalar(2, top * 36000),
                Scalar(3, right * 36000), Scalar(4, bottom * 36000)));
        }

        byte[] Shape(int id, bool picture = false, bool hidden = false) => Record(0xf004, 15,
            Record(0xf00a, (picture ? 1 : 202) * 16 + 2, Int(400 + id), Int(hidden ? 8 : 0)),
            Record(0xf00b, picture ? 19 : 3, picture ? new byte[] { 4, 0x41, 1, 0, 0, 0 } : []),
            Anchor(id, picture),
            Record(0xf011, 21 * 16, Container(Scalar(1, id, 0x68))));
        var child = layout switch
        {
            Layout.Group => Record(0xf003, 15, Record(0xf004, 15, Record(0xf009, 1, Int(0), Int(0), Int(100), Int(100)),
                Anchor(7, false), Record(0xf011, 21 * 16, Container(Scalar(1, 7, 0x68)))), Shape(3)),
            Layout.Linked or Layout.Broken => Shape(3).Concat(Shape(7)).ToArray(),
            _ => Shape(3)
        };
        byte[] catalogue = new byte[36];
        WriteInt32LittleEndian(catalogue.AsSpan(24), 1);
        return [.. Record(0xf000, 15, Record(0xf001, 31, Record(0xf007, 98, catalogue))),
            .. Int(0), .. Record(0xf002, 15, Record(0xf003, 15, child,
                Shape(4, layout != Layout.PreviewOnly), Shape(5, layout == Layout.PreviewOnly),
                Shape(6, layout == Layout.PreviewOnly, hidden: true)))];
    }

    private static byte[] Blip(Picture picture)
    {
        if (picture == Picture.Png)
            return Record(0xf01e, 0x6e00, new byte[17], Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        if (picture == Picture.Corrupt) return [.. Int(0xf01e000), .. Int(20)];
        byte[] Op(int kind, params short[] data) =>
            [.. Int(data.Length + 3), (byte)kind, (byte)(kind >> 8), .. data.SelectMany(word => Int(word).Take(2))];
        var records = new List<byte>();
        records.AddRange(Op(0x20b, 0, 0));
        records.AddRange(Op(0x20c, 100, 100));
        records.AddRange(Op(0x2fc, 0, 0x6030, 0x20, 0));
        records.AddRange(Op(0x12d, 0));
        if (picture == Picture.Unsupported) records.AddRange(Op(0x1234, 1));
        records.AddRange(Op(0x324, 3, 0, 0, 100, 0, 50, 100));
        records.AddRange(Op(0));
        byte[] wmf = [1, 0, 9, 0, 0, 3, .. Int(9 + records.Count / 2), 1, 0, .. Int(10), 0, 0, .. records];
        return Record(0xf01b, 0x2160, new byte[16], Int(wmf.Length), new byte[24], Int(wmf.Length), [0xfe, 0xfe], wmf);
    }

    private static byte[] Summary()
    {
        // Bottom-up 2x2 BGR rows. Padding is deliberately nonzero.
        byte[] dib = [.. Int(40), .. Int(2), .. Int(2), 1, 0, 24, 0, .. new byte[24],
            255, 0, 0, 0, 255, 0, 7, 7, 0, 0, 255, 255, 255, 255, 8, 8];
        byte[] value = [.. Int(71), .. Int(8 + dib.Length), .. Int(-1), .. Int(8), .. dib];
        return [0xfe, 0xff, .. new byte[22], .. Int(1),
            .. new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9").ToByteArray(), .. Int(48),
            .. Int(16 + value.Length), .. Int(1), .. Int(17), .. Int(16), .. value];
    }
}
