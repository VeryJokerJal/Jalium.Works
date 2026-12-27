using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    private sealed record SourcePage(int Id, int[] Objects, bool Master, int? MasterId, bool Printable);
    private sealed record SourceObject(int Id, int Kind, int? Parent, int? Story, int? Previous, int? Next);
    private sealed record Layout(double Width, double Height, SourcePage[] Pages, Dictionary<int, SourcePage> Masters,
        Dictionary<int, SourceObject> Objects);
    private Layout? _layout;
    private int[] _palette = [];
    private int _fieldCount;

    private readonly record struct Field(byte Id, byte Type, ReadOnlyMemory<byte> Data)
    {
        internal int Number => Data.Length switch
        {
            4 => I32(Data.Span, 0),
            2 => U16(Data.Span, 0),
            _ => throw Bad()
        };
    }

    // Length-prefixed records share a two-byte id/type header. Traverse only directories and known body fields.
    private IEnumerable<Field> Fields(ReadOnlyMemory<byte> container)
    {
        if (container.Length < 4) throw Bad();
        int end = U32(container.Span, 0);
        if (end > container.Length || end < 4) throw Bad();
        for (int cursor = 4; cursor < end;)
        {
            if (cursor > end - 2 || ++_fieldCount > 250_000) throw Bad();
            if (_fieldCount % 256 == 0) token.ThrowIfCancellationRequested();
            byte id = container.Span[cursor++], type = container.Span[cursor++];
            int length = type switch
            {
                0 or 5 or 8 or 0x0a or 0x78 => 0,
                7 or 0x10 or 0x12 or 0x18 or 0x1a => 2,
                0x20 or 0x22 or 0x58 or 0x68 or 0x70 or 0xb8 => 4,
                0x28 => 8,
                0x38 => 16,
                0x48 => 24,
                0x80 or 0x82 or 0x88 or 0x8a or 0x90 or 0x98 or 0xa0 or 0xc0
                    when cursor <= end - 4 && U32(container.Span, cursor) >= 4 => U32(container.Span, cursor),
                _ => throw Bad()
            };
            if (length > end - cursor) throw Bad();
            yield return new(id, type, container.Slice(cursor, length));
            cursor += length;
        }
    }

    private void ReadLayout(byte[] source, byte[]? drawing)
    {
        int trailer = U32(source, 26);
        if (trailer < 30 || trailer >= source.Length) throw Bad();
        Field directory = Fields(source.AsMemory(trailer)).FirstOrDefault(item => item.Type == 0x90);
        var objects = new Dictionary<int, SourceObject>();
        var pages = new Dictionary<int, SourcePage>();
        int[]? order = null;
        double width = 0, height = 0;
        int sequence = -1;
        long inspected = 0;
        foreach (var entry in Fields(directory.Data))
        {
            if (++sequence > 32_768) throw Bad();
            if (entry.Type != 0x88) continue;
            int kind = 0, offset = 0;
            int? parent = null;
            foreach (var field in Fields(entry.Data))
            {
                if (field.Id == 2) kind = field.Number;
                if (field.Id == 4) offset = field.Number;
                if (field.Id == 5) parent = field.Number;
            }
            if (kind is not (0x44 or 0x43 or 0x5c or 1 or 0x20 or 0x30 or 0x31 or 0x10 or 0x63)) continue;
            if (offset < 30 || offset > trailer - 4) throw Bad();
            int length = U32(source, offset);
            if (length < 4 || length > trailer - offset || (inspected += length) > source.Length * 2L) throw Bad();
            var body = source.AsMemory(offset, length);
            switch (kind)
            {
                case 0x63:
                    if (_tableCells.Count >= MaxObjects || parent is not int owner) throw Bad();
                    _tableCells.Add(sequence, (owner, body));
                    break;
                case 0x44:
                    if (order is not null) throw Bad();
                    foreach (var item in Fields(body))
                    {
                        if (item.Id == 2 && item.Type == 0xa0) order = Ids(item, MaxPages * 3);
                        if (item.Id != 0x12 || item.Type != 0x88) continue;
                        foreach (var dimension in Fields(item.Data))
                        {
                            if (dimension.Id == 1) width = dimension.Number / 12_700d;
                            if (dimension.Id == 2) height = dimension.Number / 12_700d;
                        }
                    }
                    break;
                case 0x43:
                    if (pages.Count >= MaxPages * 3) throw Bad();
                    pages.Add(sequence, Page(sequence, body));
                    break;
                case 0x5c:
                    if (_palette.Length == 0)
                        foreach (var list in Fields(body).Where(value => value.Id == 2 && value.Type == 0xa0))
                            // A reserved entry still occupies its palette index.
                            _palette = [.. Fields(list.Data).Take(256).Select(color =>
                                color.Type == 0x88 ? Fields(color.Data).FirstOrDefault(value => value.Id == 1).Number : -1)];
                    break;
                default:
                    if (objects.Count >= MaxObjects) throw Bad();
                    if (kind == 0x10) _tables.Add(sequence, body);
                    int? story = null, previous = null, next = null;
                    if (kind is 1 or 0x20)
                    {
                        foreach (var item in Fields(body))
                        {
                            if (item.Id == 0x27) story = item.Number;
                            if (item.Id == 0x36 && item.Data.Length == 4) previous = item.Number;
                            if (item.Id == 0x37 && item.Data.Length == 4) next = item.Number;
                        }
                    }
                    if (kind is 0x30 or 0x31)
                        foreach (var list in Fields(body).Where(field => field.Id == 0x15 && field.Type == 0xa0))
                            if (!_children.TryAdd(sequence, Ids(list, MaxObjects))) throw Bad();
                    objects.Add(sequence, new(sequence, kind, parent, story, previous, next));
                    break;
            }
        }
        if (width is < 72 or > 3600 || height is < 72 or > 3600 || order is null || drawing is null) throw Bad();
        var ordered = order.Where(id => pages.TryGetValue(id, out var page) && page.Printable)
            .Select(id => pages[id]).ToArray();
        if (ordered.Length is < 1 or > MaxPages || ordered.Sum(page => page.Objects.Length) > MaxObjects) throw Bad();
        ReadDrawing(drawing, width, height);
        var masters = pages.Values.Where(page => page.Master).Select(page => Expand(page, objects, null))
            .ToDictionary(page => page.Id);
        _layout = new(width, height, [.. ordered.Select((page, index) => Expand(page, objects, index + 1))], masters, objects);
    }

    private int[] Ids(Field list, int max)
    {
        var ids = Fields(list.Data).Where(field => field.Type == 0x70).Take(max + 1).Select(field => field.Number).ToArray();
        if (ids.Length > max || ids.Distinct().Count() != ids.Length) throw Bad();
        return ids;
    }

    private SourcePage Page(int sequence, ReadOnlyMemory<byte> body)
    {
        int[] objects = [];
        int? role = null, masterId = null;
        bool master = false;
        foreach (var item in Fields(body))
        {
            if (item.Id == 2 && item.Type == 0xa0) objects = Ids(item, MaxObjects);
            if (item.Id == 6 && item.Type == 0x28) role = U32(item.Data.Span, 0);
            if (item.Id == 13) masterId = item.Number;
            if (item.Id == 16) master = item.Number == 3;
        }
        return new(sequence, objects, master, masterId, !master && (role == 1 || objects.Length > 0));
    }
}
