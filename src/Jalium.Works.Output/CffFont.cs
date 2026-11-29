using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>One CFF outline expressed in em units with an upward Y axis.</summary>
internal sealed record CffGlyph(FixedPathSegment[] Path, NativePdfBox? Bounds);

/// <summary>A single CFF version 1 font and its Type 2 outlines.</summary>
internal sealed partial class CffFont
{
    private const int CharstringType = 0xC06, FontMatrix = 0xC07, Ros = 0xC1E, FdArray = 0xC24, FdSelect = 0xC25;
    private static readonly NativePdfTextMatrix DefaultMatrix = new(.001, 0, 0, .001, 0, 0);
    private readonly Index _charStrings, _globalSubrs, _strings;
    private readonly FontDictionary[] _dictionaries;
    private readonly byte[]? _dictionaryByGlyph;
    private readonly ushort[] _charset;
    private readonly Dictionary<ushort, ushort> _glyphByCid = [];
    private readonly Dictionary<ushort, NativePdfBox?> _bounds = [];
    private readonly ReadOnlyMemory<byte> _nameKeyedProgram;
    private readonly int _encodingOffset;
    private readonly NativePdfReadBudget _budget;

    internal CffFont(ReadOnlyMemory<byte> data, bool? cidKeyed, NativePdfReadBudget budget)
    {
        _budget = budget;
        var header = new Reader(data.Span);
        if (header.Byte() != 1 || header.Byte() != 0) throw NativePdfStructure.Invalid();
        int headerSize = header.Byte(), offsetSize = header.Byte();
        if (headerSize < 4 || offsetSize is < 1 or > 4) throw NativePdfStructure.Invalid();
        int offset = headerSize;
        var name = ReadIndex(data, ref offset, budget);
        var top = ReadIndex(data, ref offset, budget);
        _strings = ReadIndex(data, ref offset, budget);
        _globalSubrs = ReadIndex(data, ref offset, budget);
        if (name.Count != 1 || name.Item(0).IsEmpty || top.Count != 1) throw NativePdfStructure.Invalid();
        var fontName = name.Item(0);
        if (fontName.Length <= 127) Name = Encoding.ASCII.GetString(fontName);
        var dictionary = ReadDictionary(top.Item(0), budget);
        bool hasCidKeys = dictionary.ContainsKey(Ros);
        if (cidKeyed.HasValue && cidKeyed.Value != hasCidKeys || dictionary.ContainsKey(0xC14) ||
            (dictionary.ContainsKey(CharstringType) && Operand(dictionary, CharstringType) != 2) ||
            (dictionary.ContainsKey(0xC05) && Operand(dictionary, 0xC05) != 0))
            throw NativePdfStructure.Invalid();
        int charStrings = Operand(dictionary, 17);
        _charStrings = ReadIndex(data, ref charStrings, budget);
        if (_charStrings.Count == 0) throw NativePdfStructure.Invalid();
        int charset = dictionary.ContainsKey(15) ? Operand(dictionary, 15) : 0;
        _charset = ReadCharset(data.Span, charset, _charStrings.Count, hasCidKeys, budget);
        var matrix = ReadMatrix(dictionary);
        if (!hasCidKeys)
        {
            _nameKeyedProgram = data;
            _encodingOffset = dictionary.ContainsKey(16) ? Operand(dictionary, 16) : 0;
            _dictionaries = [new(ReadLocalSubrs(data, dictionary, budget), matrix ?? DefaultMatrix)];
            return;
        }

        int dictOffset = Operand(dictionary, FdArray);
        var dicts = ReadIndex(data, ref dictOffset, budget);
        if (dicts.Count is < 1 or > 256) throw NativePdfStructure.Invalid();
        _dictionaryByGlyph = ReadFdSelect(data.Span, Operand(dictionary, FdSelect), _charStrings.Count, dicts.Count, budget);
        _dictionaries = new FontDictionary[dicts.Count];
        for (int index = 0; index < dicts.Count; index++)
        {
            var fields = ReadDictionary(dicts.Item(index), budget);
            var localMatrix = ReadMatrix(fields);
            var combined = (matrix, localMatrix) switch
            {
                ({ } parent, { } child) => child.Then(parent),
                _ => localMatrix ?? matrix ?? DefaultMatrix
            };
            _dictionaries[index] = new(ReadLocalSubrs(data, fields, budget), combined);
        }
        for (int glyph = 1; glyph < _charset.Length; glyph++)
        {
            ushort cid = _charset[glyph];
            if (cid == 0 || !_glyphByCid.TryAdd(cid, (ushort)glyph)) throw NativePdfStructure.Invalid();
        }
    }

    internal ushort GlyphForCid(ushort cid) => _glyphByCid.GetValueOrDefault(cid);
    internal string? Name { get; }
    internal int GlyphCount => _charStrings.Count;

    internal ushort[]? ReadCustomEncoding()
    {
        if (_encodingOffset == 0) return null; // StandardEncoding
        if (_encodingOffset == 1) throw NativePdfStructure.Invalid(); // ExpertEncoding
        var reader = new Reader(_nameKeyedProgram.Span, _encodingOffset);
        int format = reader.Byte();
        bool supplements = (format & 0x80) != 0;
        format &= 0x7f;
        if (format > 1) throw NativePdfStructure.Invalid();
        int groups = reader.Byte(), glyph = 1;
        var codes = new ushort[256];
        for (int group = 0; group < groups; group++)
        {
            int first = reader.Byte(), count = format == 0 ? 1 : reader.Byte() + 1;
            if (count > GlyphCount - glyph || first + count > codes.Length) throw NativePdfStructure.Invalid();
            for (int code = first; code < first + count; code++)
                Assign(code, (ushort)glyph++);
        }
        if (supplements)
        {
            int count = reader.Byte();
            var bySid = new Dictionary<ushort, ushort>();
            for (int index = 1; index < _charset.Length; index++)
            {
                _budget.Read();
                if (!bySid.TryAdd(_charset[index], (ushort)index)) throw NativePdfStructure.Invalid();
            }
            for (int i = 0; i < count; i++)
            {
                int code = reader.Byte();
                if (!bySid.TryGetValue((ushort)reader.Word(), out var inherited)) throw NativePdfStructure.Invalid();
                Assign(code, inherited);
            }
        }
        return codes;

        void Assign(int code, ushort id)
        {
            _budget.Read();
            if (codes[code] != 0) throw NativePdfStructure.Invalid();
            codes[code] = id;
        }
    }

    internal NativePdfBox? GetBounds(ushort glyph)
    {
        if (glyph == 0 || glyph >= _charStrings.Count) throw NativePdfStructure.Invalid();
        if (_bounds.TryGetValue(glyph, out var bounds)) return bounds;
        var dictionary = _dictionaries[_dictionaryByGlyph?[glyph] ?? 0];
        var program = new CharString(dictionary.LocalSubrs, _globalSubrs, dictionary.Matrix, _budget);
        bounds = program.ReadBounds(_charStrings.Item(glyph));
        _bounds.Add(glyph, bounds);
        return bounds;
    }

    internal CffGlyph ReadGlyph(ushort glyph)
    {
        if (glyph >= GlyphCount) throw NativePdfStructure.Invalid();
        var dictionary = _dictionaries[_dictionaryByGlyph?[glyph] ?? 0];
        var path = new List<FixedPathSegment>();
        var program = new CharString(dictionary.LocalSubrs, _globalSubrs, dictionary.Matrix, _budget, path);
        var bounds = program.ReadBounds(_charStrings.Item(glyph));
        return new(path.ToArray(), bounds);
    }

    internal string GlyphName(ushort glyph)
    {
        int sid = _charset[glyph];
        if (sid < StandardStrings.Length) return StandardStrings[sid];
        var name = _strings.Item(sid - StandardStrings.Length);
        if (name.Length is < 1 or > 127) throw NativePdfStructure.Invalid();
        foreach (byte value in name)
            if (value is < 33 or > 126) throw NativePdfStructure.Invalid();
        return Encoding.ASCII.GetString(name);
    }

    private readonly record struct FontDictionary(Index LocalSubrs, NativePdfTextMatrix Matrix);

    private static NativePdfTextMatrix? ReadMatrix(Dictionary<int, double[]> fields)
    {
        if (!fields.TryGetValue(FontMatrix, out var items)) return null;
        if (items.Length != 6 || items.Any(item => Math.Abs(item) > 1000) ||
            items[0] * items[3] == items[1] * items[2]) throw NativePdfStructure.Invalid();
        return new(items[0], items[1], items[2], items[3], items[4], items[5]);
    }

    private static Index ReadLocalSubrs(ReadOnlyMemory<byte> data, Dictionary<int, double[]> dictionary, NativePdfReadBudget budget)
    {
        if (!dictionary.TryGetValue(18, out var items)) return default;
        if (items.Length != 2) throw NativePdfStructure.Invalid();
        int size = NonnegativeInteger(items[0]), start = NonnegativeInteger(items[1]);
        var reader = new Reader(data.Span, start);
        var fields = ReadDictionary(reader.Take(size), budget);
        if (!fields.ContainsKey(19)) return default;
        int relative = Operand(fields, 19);
        if (relative < size || relative > data.Length - start) throw NativePdfStructure.Invalid();
        int offset = start + relative;
        return ReadIndex(data, ref offset, budget);
    }

    private static ushort[] ReadCharset(ReadOnlySpan<byte> data, int offset, int glyphCount, bool cid, NativePdfReadBudget budget)
    {
        var values = new ushort[glyphCount];
        if (offset < 3)
        {
            if (cid || offset != 0 || glyphCount > 229) throw NativePdfStructure.Invalid();
            // The ISOAdobe charset enumerates the first 229 standard string IDs in order.
            for (ushort glyph = 1; glyph < glyphCount; glyph++) values[glyph] = glyph;
            return values;
        }
        var reader = new Reader(data, offset);
        int format = reader.Byte();
        if (format > 2) throw NativePdfStructure.Invalid();
        int next = 1;
        while (next < glyphCount)
        {
            budget.Read();
            int first = reader.Word();
            int count = 1 + (format == 0 ? 0 : format == 1 ? reader.Byte() : reader.Word());
            if (count > glyphCount - next || first + count > 65536) throw NativePdfStructure.Invalid();
            for (int i = 0; i < count; i++) values[next++] = (ushort)(first + i);
        }
        return values;
    }

    private static byte[] ReadFdSelect(ReadOnlySpan<byte> data, int offset, int glyphCount, int dictionaryCount, NativePdfReadBudget budget)
    {
        var reader = new Reader(data, offset);
        int format = reader.Byte();
        var result = new byte[glyphCount];
        if (format == 0)
        {
            reader.Take(glyphCount).CopyTo(result);
            if (result.Any(value => value >= dictionaryCount)) throw NativePdfStructure.Invalid();
            return result;
        }
        if (format != 3) throw NativePdfStructure.Invalid();
        int ranges = reader.Word(), start = reader.Word();
        if (ranges is < 1 || ranges > glyphCount || start != 0) throw NativePdfStructure.Invalid();
        for (int i = 0; i < ranges; i++)
        {
            budget.Read();
            byte font = (byte)reader.Byte();
            int end = reader.Word();
            if (font >= dictionaryCount || end <= start || end > glyphCount) throw NativePdfStructure.Invalid();
            result.AsSpan(start, end - start).Fill(font);
            start = end;
        }
        if (start != glyphCount) throw NativePdfStructure.Invalid();
        return result;
    }

    private static int Operand(Dictionary<int, double[]> dictionary, int operation)
    {
        if (!dictionary.TryGetValue(operation, out var values) || values.Length != 1)
            throw NativePdfStructure.Invalid();
        return NonnegativeInteger(values[0]);
    }

    private static int NonnegativeInteger(double value) => value is >= 0 and <= int.MaxValue && value == Math.Truncate(value)
        ? (int)value : throw NativePdfStructure.Invalid();

    private static Dictionary<int, double[]> ReadDictionary(ReadOnlySpan<byte> data, NativePdfReadBudget budget)
    {
        var reader = new Reader(data);
        var fields = new Dictionary<int, double[]>();
        Span<double> operands = stackalloc double[48];
        int count = 0;
        while (!reader.AtEnd)
        {
            budget.Read();
            int value = reader.Byte();
            if (value >= 32 || value is 28 or 29 or 30)
            {
                if (count == operands.Length || value == 255) throw NativePdfStructure.Invalid();
                operands[count++] = value switch
                {
                    29 => reader.Int32(),
                    30 => ReadReal(ref reader),
                    _ => reader.Number(value)
                };
                continue;
            }
            int operation = value == 12 ? 0xC00 | reader.Byte() : value;
            if (!fields.TryAdd(operation, operands[..count].ToArray())) throw NativePdfStructure.Invalid();
            count = 0;
        }
        if (count != 0) throw NativePdfStructure.Invalid();
        return fields;
    }

    private static double ReadReal(ref Reader reader)
    {
        Span<char> buffer = stackalloc char[64];
        int used = 0;
        for (;;)
        {
            int value = reader.Byte();
            if (Append(value >> 4, buffer, ref used) || Append(value & 15, buffer, ref used)) break;
        }
        return double.TryParse(buffer[..used], NumberStyles.Float, CultureInfo.InvariantCulture, out double result) &&
            double.IsFinite(result) ? result : throw NativePdfStructure.Invalid();

        static bool Append(int nibble, Span<char> buffer, ref int used)
        {
            if (nibble == 15) return true;
            if (used > buffer.Length - 2 || nibble == 13) throw NativePdfStructure.Invalid();
            buffer[used++] = nibble < 10 ? (char)('0' + nibble) : nibble switch { 10 => '.', 11 or 12 => 'E', _ => '-' };
            if (nibble == 12) buffer[used++] = '-';
            return false;
        }
    }

    private static Index ReadIndex(ReadOnlyMemory<byte> data, ref int offset, NativePdfReadBudget budget)
    {
        var reader = new Reader(data.Span, offset);
        int count = reader.Word();
        if (count == 0)
        {
            offset = reader.Position;
            return default;
        }
        int size = reader.Byte();
        if (size is < 1 or > 4) throw NativePdfStructure.Invalid();
        int[] offsets = new int[count + 1];
        int previous = 1;
        for (int i = 0; i <= count; i++)
        {
            budget.Read();
            int value = reader.Offset(size);
            if (value < previous || i == 0 && value != 1) throw NativePdfStructure.Invalid();
            offsets[i] = value - 1;
            previous = value;
        }
        int start = reader.Position, length = offsets[^1];
        reader.Take(length);
        offset = reader.Position;
        return new(data.Slice(start, length), offsets);
    }

    private readonly record struct Index(ReadOnlyMemory<byte> Data, int[]? Offsets)
    {
        internal int Count => Offsets is { } offsets ? offsets.Length - 1 : 0;

        internal ReadOnlySpan<byte> Item(int index) => Offsets is { } offsets && (uint)index < (uint)Count
            ? Data.Span[offsets[index]..offsets[index + 1]] : throw NativePdfStructure.Invalid();
    }

    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> _data;
        internal Reader(ReadOnlySpan<byte> data, int offset = 0)
        {
            _data = data;
            Position = offset;
        }
        internal int Position { get; private set; }
        internal bool AtEnd => Position == _data.Length;

        internal ReadOnlySpan<byte> Take(int length)
        {
            if ((uint)Position > (uint)_data.Length || (uint)length > (uint)(_data.Length - Position))
                throw NativePdfStructure.Invalid();
            var bytes = _data.Slice(Position, length);
            Position += length;
            return bytes;
        }

        internal int Byte() => Take(1)[0];
        internal int Word() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        internal int Int32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));

        internal int Offset(int size)
        {
            uint value = 0;
            foreach (byte next in Take(size)) value = value << 8 | next;
            return value <= int.MaxValue ? (int)value : throw NativePdfStructure.Invalid();
        }

        internal double Number(int code) => code switch
        {
            28 => BinaryPrimitives.ReadInt16BigEndian(Take(2)),
            >= 32 and <= 246 => code - 139,
            >= 247 and <= 250 => (code - 247) * 256 + Byte() + 108,
            >= 251 and <= 254 => -(code - 251) * 256 - Byte() - 108,
            255 => Int32() / 65536d,
            _ => throw NativePdfStructure.Invalid()
        };
    }
}
