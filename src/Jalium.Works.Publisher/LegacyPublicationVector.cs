using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    private long _vectorBytes;
    private int _points;
    private readonly record struct Tool(bool Pen, string Color, int Width);

    // Whitelist a small, static polygon vocabulary. A different operation invalidates the entire illustration.
    private ArtAsset ReadVector(PptRecord record)
    {
        int idBytes = record.Instance switch { 0x216 => 16, 0x217 => 32, _ => throw Bad() };
        int size = record.Int32(idBytes);
        if (size is < 18 or > 1_048_576 || (_vectorBytes += size) > 8 * 1024 * 1024 ||
            record.Int32(idBytes + 28) != record.Data.Length - idBytes - 34) throw Bad();
        var body = record.Data[(idBytes + 34)..];
        if (record.Byte(idBytes + 32) == 0)
        {
            using var packed = new MemoryStream(body.ToArray(), writable: false);
            using var zlib = new ZLibStream(packed, CompressionMode.Decompress);
            byte[] bytes = new byte[size];
            zlib.ReadExactly(bytes);
            if (zlib.ReadByte() != -1) throw Bad();
            body = bytes;
        }
        else if (record.Byte(idBytes + 32) != 0xfe || size != body.Length) throw Bad();
        var drawing = Translate(body.Span);
        var picture = SlideVisualAsset.ReadSvg(Encoding.UTF8.GetBytes(drawing));
        var svg = SlideSvgDrawing.Read(picture.Bytes.AsSpan());
        if (svg.Limited || svg.Paths.IsEmpty) throw Bad();
        return new(DocumentOutput.CreateSvgPreview(svg) ?? throw Bad(), picture);
    }

    private string Translate(ReadOnlySpan<byte> bytes)
    {
        // Some producers include the stripped 22-byte placeable header in mtSize. The enclosing
        // OfficeArt length, every record and the exact EOF position must still agree.
        long extra = U32(bytes, 6) * 2L - bytes.Length;
        if (U16(bytes, 0) is not (1 or 2) || U16(bytes, 2) != 9 || extra is not (0 or 22) ||
            U16(bytes, 10) is < 1 or > 256) throw Bad();
        var handles = new Tool?[U16(bytes, 10)];
        var brush = new Tool(false, "#FFFFFF", 0);
        var pen = new Tool(true, "#000000", 1);
        int x = 0, y = 0, width = 0, height = 0, cursor = 18, polygons = 0;
        bool evenOdd = true, saved = false, restored = false;
        var svg = new StringBuilder();
        for (int index = 0; index < 16_384; index++)
        {
            token.ThrowIfCancellationRequested();
            int length = checked(U32(bytes, cursor) * 2);
            if (length < 6 || length > bytes.Length - cursor) throw Bad();
            var item = bytes.Slice(cursor, length);
            cursor += length;
            int code = U16(item, 4);
            if (restored && code != 0) throw Bad();
            switch (code)
            {
                case 0x001e when index == 0 && length == 6:
                    saved = true;
                    break;
                case 0x0127 when saved && length == 8 && U16(item, 6) == 0xffff:
                    restored = true;
                    break;
                case 0x0102 when U16(item, 6) == 1:
                case 0x0103 when polygons == 0 && U16(item, 6) == 8:
                case 0x0107 when U16(item, 6) == 3:
                    break;
                case 0x0416 when polygons == 0 && width > 0 && height > 0 &&
                    ReadInt16LittleEndian(item[6..]) == y + height && ReadInt16LittleEndian(item[8..]) == x + width &&
                    ReadInt16LittleEndian(item[10..]) == y && ReadInt16LittleEndian(item[12..]) == x:
                    break;
                case 0x020b when polygons == 0:
                    x = ReadInt16LittleEndian(item[8..]);
                    y = ReadInt16LittleEndian(item[6..]);
                    break;
                case 0x020c when polygons == 0:
                    width = ReadInt16LittleEndian(item[8..]);
                    height = ReadInt16LittleEndian(item[6..]);
                    break;
                case 0x0104 when U16(item, 6) == 13:
                    break;
                case 0x0106 when U16(item, 6) is 1 or 2:
                    evenOdd = U16(item, 6) == 1;
                    break;
                case 0x02fc:
                case 0x02fa:
                    bool line = code == 0x02fa;
                    int handle = Array.IndexOf(handles, null);
                    int style = U16(item, 6);
                    if (handle < 0 || style != 0 && style != (line ? 5 : 1)) throw Bad();
                    string color = style == 0 ? Rgb(I32(item, line ? 12 : 8)) : "none";
                    handles[handle] = new(line, color, line ? Math.Max(1, U16(item, 8)) : 0);
                    break;
                case 0x012d:
                case 0x01f0:
                    int slot = U16(item, 6);
                    if (slot >= handles.Length || handles[slot] is not { } selected) throw Bad();
                    if (code == 0x01f0) handles[slot] = null;
                    else if (selected.Pen) pen = selected;
                    else brush = selected;
                    break;
                case 0x0324:
                case 0x0325:
                case 0x0538:
                    if (width == 0 || height == 0 || ++polygons > 512) throw Bad();
                    bool lineStrip = code == 0x0325;
                    bool compound = code == 0x0538;
                    int paths = compound ? U16(item, 6) : 1;
                    if (paths is < 1 or > 256) throw Bad();
                    int position = compound ? 8 + 2 * paths : 8;
                    svg.Append(compound ? "<path" : lineStrip ? "<polyline" : "<polygon")
                        .Append(" fill='").Append(lineStrip ? "none" : brush.Color)
                        .Append("' fill-rule='").Append(evenOdd ? "evenodd" : "nonzero")
                        .Append("' stroke='").Append(pen.Color)
                        .Append("' stroke-width='").Append(pen.Width).Append(compound ? "' d='" : "' points='");
                    for (int path = 0; path < paths; path++)
                    {
                        int count = U16(item, compound ? 8 + 2 * path : 6);
                        if (count < (lineStrip ? 2 : 3) || count > (length - position) / 4 || (_points += count) > 120_000)
                            throw Bad();
                        for (int i = 0; i < count; i++)
                        {
                            int a = (ReadInt16LittleEndian(item[position..]) - x) * Math.Sign(width);
                            int b = (ReadInt16LittleEndian(item[(position + 2)..]) - y) * Math.Sign(height);
                            if (compound && i == 0) svg.Append('M');
                            svg.Append(FormattableString.Invariant($"{a},{b} "));
                            position += 4;
                        }
                        if (compound) svg.Append('Z');
                    }
                    if (position != length || svg.Length > SlideVisualAsset.MaximumSvgBytes) throw Bad();
                    svg.Append("'/>");
                    break;
                case 0 when saved == restored && length == 6 && cursor == bytes.Length && polygons > 0:
                    int w = Math.Abs(width), h = Math.Abs(height);
                    double scale = 150d / Math.Max(w, h);
                    var start = FormattableString.Invariant($"<svg xmlns='http://www.w3.org/2000/svg' width='{w * scale:0.###}' height='{h * scale:0.###}' viewBox='0 0 {w} {h}'>");
                    return start + svg + "</svg>";
                default: throw Bad();
            }
        }
        throw Bad();
    }
}
