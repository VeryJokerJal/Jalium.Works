using System.Text;

namespace Jalium.Works.Output;

internal sealed class NativePdfUnicodeMap(string name, NativePdfCodeSpace codeSpace, Dictionary<NativePdfCharacterCode, string> entries,
    NativePdfUnicodeMap? inherited = null)
{
    private static readonly UnicodeEncoding Utf16 = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private readonly Dictionary<NativePdfCharacterCode, string> _entries = entries;
    private readonly NativePdfUnicodeMap? _inherited = inherited;

    internal string Name { get; } = name;
    internal NativePdfCodeSpace CodeSpace { get; } = codeSpace;

    internal static NativePdfUnicodeMap SingleByte(Dictionary<ushort, string> entries) =>
        new(string.Empty, NativePdfCodeSpace.SingleByte, entries.ToDictionary(entry => new NativePdfCharacterCode(entry.Key, 1), entry => entry.Value));

    internal string Translate(NativePdfCharacterCode code) => Find(code) ?? throw NativePdfStructure.Invalid();

    internal string? Find(NativePdfCharacterCode code) => _entries.TryGetValue(code, out string? value)
        ? value : _inherited?.Find(code);

    internal Dictionary<ushort, string> FixedWidth(int codeBytes)
    {
        if (!CodeSpace.HasCodeLength(codeBytes)) throw NativePdfStructure.Invalid();
        var map = _inherited?.FixedWidth(codeBytes) ?? new(_entries.Count);
        foreach (var (code, value) in _entries) map[(ushort)code.Value] = value;
        return map;
    }

    internal static Dictionary<ushort, string> Read(byte[] bytes, NativePdfReadBudget budget, int codeBytes = 2) =>
        Read(bytes, budget, out _, codeBytes);

    internal static Dictionary<ushort, string> Read(byte[] bytes, NativePdfReadBudget budget, out string name, int codeBytes = 2)
    {
        var map = ReadCMap(bytes, budget, fixedLength: codeBytes);
        name = map.Name;
        return map.FixedWidth(codeBytes);
    }

    internal static NativePdfUnicodeMap ReadCMap(byte[] bytes, NativePdfReadBudget budget, NativePdfUnicodeMap? inherited = null,
        int fixedLength = 0, bool allowEmpty = false)
    {
        var input = new NativePdfStructureCursor(bytes, 0, bytes.Length, budget);
        string name = NativePdfCMap.ReadHeader(ref input, type: 2, inherited?.Name);
        var codeSpace = NativePdfCodeSpace.Read(ref input, budget, inherited?.CodeSpace, fixedLength);
        var map = new Dictionary<NativePdfCharacterCode, string>();
        Span<byte> unicode = stackalloc byte[512];
        while (!input.TryKeyword("endcmap"u8))
        {
            int count = input.ReadUnsigned();
            NativePdfCMap.CheckCount(count);
            if (input.TryKeyword("beginbfchar"u8))
            {
                for (int i = 0; i < count; i++)
                {
                    var code = NativePdfCharacterCode.Read(ref input);
                    int length = input.ReadHexString(unicode);
                    Add(code, unicode[..length]);
                }
                input.ExpectKeyword("endbfchar"u8);
                continue;
            }
            input.ExpectKeyword("beginbfrange"u8);
            for (int i = 0; i < count; i++)
            {
                var range = NativePdfCodeRange.Read(ref input);
                uint start = range.First.Value, end = range.Last;
                if (input.Next == '[')
                {
                    input.OpenArray();
                    for (uint key = start; ; key++)
                    {
                        int length = input.ReadHexString(unicode);
                        Add(new(key, range.First.Length), unicode[..length]);
                        if (key == end) break;
                    }
                    if (!input.TryCloseArray()) throw NativePdfStructure.Invalid();
                }
                else
                {
                    int length = input.ReadHexString(unicode);
                    if (length == 0 || end - start > byte.MaxValue - unicode[length - 1])
                        throw NativePdfStructure.Invalid();
                    for (uint key = start; ; key++)
                    {
                        Add(new(key, range.First.Length), unicode[..length]);
                        if (key == end) break;
                        unicode[length - 1]++;
                    }
                }
            }
            input.ExpectKeyword("endbfrange"u8);
        }
        NativePdfCMap.ReadTrailer(ref input);
        if (map.Count == 0 && inherited is null && !allowEmpty) throw NativePdfStructure.Invalid();
        return new(name, codeSpace, map, inherited);

        void Add(NativePdfCharacterCode code, ReadOnlySpan<byte> value)
        {
            codeSpace.CheckCode(code, budget);
            for (int offset = 0; offset < value.Length; offset += 16) budget.Read();
            if (value.IsEmpty || !map.TryAdd(code, Decode(value))) throw NativePdfStructure.Invalid();
        }
    }

    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        if ((bytes.Length & 1) != 0) throw NativePdfStructure.Invalid();
        return Utf16.GetString(bytes);
    }
}
