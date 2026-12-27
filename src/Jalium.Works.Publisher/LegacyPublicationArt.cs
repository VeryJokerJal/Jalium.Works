using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    private sealed record ArtShape(int Kind, LogicalBounds? Box, int Picture, string? Fill, bool Hidden, double Rotation,
        string? Stroke, double Thickness, bool FlipVertical);
    private sealed record ArtAsset(RasterAsset Raster, SlideVisualAsset? Vector = null);
    private readonly List<int> _pictureOffsets = [];
    private readonly Dictionary<int, ArtAsset?> _decoded = [];
    private long _pixels, _assetBytes;
    private int _records;

    private void ReadPictures(byte[]? bytes)
    {
        if (bytes is null) return;
        int offset = 0;
        foreach (var item in PptRecord.ReadSequence(bytes))
        {
            token.ThrowIfCancellationRequested();
            if (_pictures.Count >= 256) throw Bad();
            _pictures.Add(offset, item);
            offset += PptRecord.HeaderSize + item.Data.Length;
        }
    }

    private void ReadDrawing(ReadOnlyMemory<byte> bytes, double width, double height)
    {
        var header = PptRecord.Read(bytes, 0);
        if (header.Type != 0xf000) throw Bad();
        foreach (var record in Items(header))
        {
            if (record.Type != 0xf001) continue;
            foreach (var entry in Items(record))
            {
                if (entry.Type != 0xf007 || _pictureOffsets.Count >= 256) throw Bad();
                _pictureOffsets.Add(entry.Int32(24) > 0 ? entry.Int32(28) : -1);
            }
        }
        int at = PptRecord.HeaderSize + header.Data.Length;
        for (int page = 0; at < bytes.Length; page++)
        {
            token.ThrowIfCancellationRequested();
            if (page > MaxPages * 3 || bytes.Length - at < 12) throw Bad();
            // Each drawing container has a four-byte Publisher drawing number ahead of its OfficeArt header.
            var drawing = PptRecord.Read(bytes, at + 4);
            if (drawing.Type != 0xf002) throw Bad();
            at += 4 + PptRecord.HeaderSize + drawing.Data.Length;
            Visit(drawing, 0);
        }

        void Visit(PptRecord parent, int depth)
        {
            if (depth > 16) throw Bad();
            foreach (var record in Items(parent))
                if (record.Type == 0xf003) Visit(record, depth + 1);
                else if (record.Type == 0xf004) ReadShape(record, width, height);
        }
    }

    private IEnumerable<PptRecord> Items(PptRecord parent)
    {
        foreach (var item in parent.Children)
        {
            if (++_records > 100_000) throw Bad();
            if (_records % 128 == 0) token.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    private void ReadShape(PptRecord shape, double width, double height)
    {
        int? id = null, color = null, stroke = null;
        int kind = 0, picture = 0;
        bool hidden = false, filled = true, outlined = true, flipped = false;
        double rotation = 0, thickness = .75;
        LogicalBounds? bounds = null, local = null, grid = null;
        foreach (var atom in Items(shape))
        {
            switch (atom.Type)
            {
                case 0xf00a:
                    kind = atom.Instance;
                    hidden |= (atom.UInt32(4) & 8) != 0;
                    flipped = (atom.UInt32(4) & 0x80) != 0;
                    break;
                case 0xf00b:
                    if (atom.Instance * 6 > atom.Data.Length) throw Bad();
                    for (int i = 0; i < atom.Instance; i++)
                    {
                        int key = atom.UInt16(i * 6);
                        if ((key & 0x8000) != 0) continue;
                        int value = atom.Int32(i * 6 + 2);
                        switch (key & 0x3fff)
                        {
                            case 4: rotation = (value / 65536d) % 360; break;
                            case 0x104: picture = value; break;
                            case 0x181: color = value; break;
                            case 0x1bf: filled = (value & 0x100010) != 0x100000; break;
                            case 0x1c0: stroke = value; break;
                            case 0x1cb: thickness = Math.Clamp(value / 12700d, .25, 50); break;
                            case 0x1ff: outlined = (value & 0x80008) != 0x80000; break;
                            case 0x3bf: hidden |= (value & 0x20002) == 0x20002; break;
                        }
                    }
                    break;
                case 0xf009: grid = GroupBox(atom); break;
                case 0xf00f: local = GroupBox(atom, kind == 20); break;
                case 0xf010:
                    bounds = Anchor(atom.Data, width, height, kind == 20);
                    break;
                case 0xf011:
                    foreach (var field in Fields(atom.Data))
                        if (field.Id == 1) id = field.Number;
                    break;
            }
        }
        if (id is int keyId && (_shapes.Count >= MaxObjects ||
            !_shapes.TryAdd(keyId, new(kind, bounds, picture, filled ? Paint(color) : null, hidden, rotation,
                outlined ? Paint(stroke) : null, thickness, flipped)))) throw Bad();
        if (id is int entry)
        {
            if (local is not null) _local.Add(entry, local);
            if (grid is not null) _grids.Add(entry, grid);
        }
    }

    private LogicalBounds? Anchor(ReadOnlyMemory<byte> bytes, double width, double height, bool line)
    {
        Span<int?> edges = [null, null, null, null];
        foreach (var item in Fields(bytes))
            if (item.Id is >= 1 and <= 4) edges[item.Id - 1] = item.Number;
        if (edges[0] is not int left || edges[1] is not int top || edges[2] is not int right || edges[3] is not int bottom)
            return null;
        double x = width / 2 + left / 12700d, y = height / 2 + top / 12700d;
        double w = (right - (double)left) / 12700, h = (bottom - (double)top) / 12700;
        if (line)
        {
            if (w == 0 && h > 0) w = .01;
            if (h == 0 && w > 0) h = .01;
        }
        if (w is < .01 or > 7200 || h is < .01 or > 7200 || x >= width || y >= height || x + w <= 0 || y + h <= 0)
            return null;
        return new(x, y, w, h);
    }

    private string? Paint(int? raw)
    {
        if (raw is not int value) return null;
        if ((value >> 24) == 8 && (value & 0x00ffffff) < _palette.Length)
            value = _palette[value & 0x00ffffff];
        if ((value >> 24) != 0) return null;
        return Rgb(value);
    }

    private static string Rgb(int bgr) => $"#{bgr & 255:X2}{bgr >> 8 & 255:X2}{bgr >> 16 & 255:X2}";

    // Resolve through the image catalogue. Unreferenced image bytes never reach the new file.
    private ArtAsset? Picture(int index)
    {
        if (index < 1 || index > _pictureOffsets.Count ||
            !_pictures.TryGetValue(_pictureOffsets[index - 1], out var record)) return null;
        int offset = _pictureOffsets[index - 1];
        if (_decoded.TryGetValue(offset, out var known)) return known;
        _decoded.Add(offset, null);
        if (_pixels > 32_000_000 || _assetBytes > 42 * 1024 * 1024) return null;
        try
        {
            var item = ReadPicture(record, index);
            _pixels += (long)item.Raster.PixelWidth * item.Raster.PixelHeight;
            _assetBytes += item.Raster.Bytes.Length + (item.Vector?.Bytes.Length ?? 0);
            if (_pixels > 32_000_000 || _assetBytes > 42 * 1024 * 1024) return null;
            RasterAssetDecoder.Decode(item.Raster);
            return _decoded[offset] = item;
        }
        catch (Exception error) when (InvalidPart(error)) { return null; }
    }

    private ArtAsset ReadPicture(PptRecord record, int number)
    {
        if (record.Type == 0xf01b) return ReadVector(record);
        if (record.Type == 0xf01e && record.Instance is 0x6e0 or 0x6e1)
        {
            var bytes = record.Data.Span[(record.Instance == 0x6e0 ? 17 : 33)..];
            if (RasterGifFrame.Matches(bytes))
            {
                var image = RasterGifFrame.Read(bytes, token, out bool animated);
                if (animated) Loss("PUB-GIF", $"插图 {number}", "动画保留为第一帧。");
                return new(image);
            }
        }
        return new(OfficeArtRaster.Read(record));
    }
}
