using System.Text;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    private void ReadStories(byte[]? data)
    {
        if (data is null || !data.AsSpan().StartsWith("CHNKINK "u8)) throw Bad();
        // Quill can chain more than one directory. Only data explicitly assigned to a story is eligible.
        var intervals = new List<(int Start, int End)> { (0, 24) };
        var streams = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        var tables = new Dictionary<int, ReadOnlyMemory<byte>>();
        int directory = 24;
        for (int count = 1; directory != -1; count++)
        {
            token.ThrowIfCancellationRequested();
            if (count > 64 || directory < 24 || directory > data.Length - 8) throw Bad();
            int length = U16(data, directory), entries = U16(data, directory + 2);
            if (entries > 20 || length < 8 + entries * 24 || length > 512) throw Bad();
            // The first directory starts 24 bytes into the first sector. Its advertised capacity
            // includes header space. Only the header and the declared entries occupy the table.
            Reserve(directory, 8 + entries * 24);
            for (int i = 0; i < entries; i++)
            {
                var entry = data.AsSpan(directory + 8 + i * 24, 24);
                if (U16(entry, 0) != 24) throw Bad();
                string name = Encoding.ASCII.GetString(entry[2..6]);
                if (name is not ("TEXT" or "STRS" or "SYID" or "TCD ")) continue;
                int start = U32(entry, 16), size = U32(entry, 20);
                Reserve(start, size);
                int index = U16(entry, 6);
                if (Encoding.ASCII.GetString(entry[12..16]) != (name is "STRS" or "TCD " ? "PLC " : name))
                    throw Bad();
                if (name == "TCD ")
                {
                    if (!tables.TryAdd(index, data.AsMemory(start, size))) throw Bad();
                    continue;
                }
                if (index != 0) throw Bad();
                if (!streams.TryAdd(name, data.AsMemory(start, size))) throw Bad();
            }
            directory = I32(data, directory + 4);
        }

        var lengths = streams.GetValueOrDefault("STRS").Span;
        var identifiers = streams.GetValueOrDefault("SYID").Span;
        var bytes = streams.GetValueOrDefault("TEXT").Span;
        if (bytes.Length is 0 or > 1_048_576 || bytes.Length % 2 != 0 || lengths.Length < 12 || identifiers.Length < 8)
            throw Bad();
        int total = U32(lengths, 0);
        if (total is < 1 or > MaxStories || total != U32(identifiers, 4) ||
            lengths.Length < 12 + total * 4 || identifiers.Length < 8 + total * 4) throw Bad();

        int cursor = 0;
        var stories = new Dictionary<int, string>();
        var cells = new Dictionary<int, string[]>();
        var controls = new List<int>();
        for (int index = 0; index < total; index++)
        {
            token.ThrowIfCancellationRequested();
            int chars = U32(lengths, 12 + index * 4);
            int id = U32(identifiers, 8 + index * 4);
            if (chars > (bytes.Length - cursor) / 2 || chars > 65_535) throw Bad();
            var raw = Utf16.GetString(bytes.Slice(cursor, chars * 2));
            var value = raw.ReplaceLineEndings("\n");
            cursor += chars * 2;
            if (value.Any(IsPlaceholder))
            {
                controls.Add(id);
                value = string.Create(value.Length, value, static (buffer, source) =>
                {
                    for (int i = 0; i < source.Length; i++)
                        buffer[i] = IsPlaceholder(source[i]) ? '\uFFFD' : source[i];
                });
            }
            else if (tables.TryGetValue(index, out var bounds) && SplitCells(raw, bounds.Span) is { } parts)
            {
                if (!cells.TryAdd(id, parts)) throw Bad();
            }
            if (!stories.TryAdd(id, value)) throw Bad();
        }
        if (cursor != bytes.Length) throw Bad();
        foreach (var item in stories) _stories.Add(item.Key, item.Value);
        foreach (var table in cells) _cellText.Add(table.Key, table.Value);
        foreach (int id in controls) Loss("PUB-CONTROL", $"正文 {id}", "未解析的控制符或内嵌标记已替换为 �。");

        static bool IsPlaceholder(char ch) => ch is '\uFFFE' or '\uFFFF' ||
            (char.IsControl(ch) && ch is not ('\n' or '\t'));

        void Reserve(int start, int length)
        {
            if (length <= 0 || start > data.Length - length ||
                intervals.Any(piece => piece.Start < start + length && piece.End > start)) throw Bad();
            intervals.Add((start, start + length));
        }
    }
}
