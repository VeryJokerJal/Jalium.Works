using System.Buffers.Binary;

namespace Jalium.Works.Output;

internal sealed class NativePdfCidCMap(string name, NativePdfCodeSpace codeSpace, Dictionary<NativePdfCharacterCode, ushort> entries,
    bool isVertical = false, NativePdfCidCMap? inherited = null)
{
    internal static NativePdfCidCMap Identity { get; } = new("Identity-H", NativePdfCodeSpace.Identity, []);
    internal static NativePdfCidCMap VerticalIdentity { get; } = new("Identity-V", NativePdfCodeSpace.Identity, [], isVertical: true);
    internal string Name { get; } = name;
    internal bool IsVertical { get; } = isVertical;
    internal bool IsIdentity => this == Identity || this == VerticalIdentity;
    private NativePdfCodeSpace CodeSpace { get; } = codeSpace;

    internal NativePdfCharacterCode ReadCode(ReadOnlySpan<byte> bytes, NativePdfReadBudget budget) => IsIdentity
        ? ReadTwoByteCode(bytes) : CodeSpace.ReadCode(bytes, budget);

    internal static NativePdfCharacterCode ReadTwoByteCode(ReadOnlySpan<byte> bytes) => bytes.Length >= 2
        ? new(BinaryPrimitives.ReadUInt16BigEndian(bytes), 2) : throw NativePdfStructure.Invalid();

    internal ushort Resolve(NativePdfCharacterCode code)
    {
        if (IsIdentity && code.Length == 2) return (ushort)code.Value;
        return entries.TryGetValue(code, out ushort cid) ? cid : inherited?.Resolve(code) ?? throw NativePdfStructure.Invalid();
    }

    internal static NativePdfCidCMap Read(byte[] bytes, NativePdfReadBudget budget, NativePdfCidCMap? inherited, bool? dictionaryVertical)
    {
        var input = new NativePdfStructureCursor(bytes, 0, bytes.Length, budget);
        string name = NativePdfCMap.ReadHeader(ref input, type: 1, inherited?.Name, out var programVertical);
        if (programVertical.HasValue && dictionaryVertical.HasValue && programVertical != dictionaryVertical)
            throw NativePdfStructure.Invalid();
        bool vertical = programVertical ?? dictionaryVertical ?? inherited?.IsVertical ?? false;
        var codeSpace = NativePdfCodeSpace.Read(ref input, budget, inherited?.CodeSpace);
        var entries = new Dictionary<NativePdfCharacterCode, ushort>();
        while (!input.TryKeyword("endcmap"u8))
        {
            int count = input.ReadUnsigned();
            if (count == 0 && input.TryKeyword("usefont"u8)) continue;
            NativePdfCMap.CheckCount(count);
            if (input.TryKeyword("begincidchar"u8))
                ReadSection(ref input, count, "endcidchar"u8, range: false, notdef: false);
            else if (input.TryKeyword("begincidrange"u8))
                ReadSection(ref input, count, "endcidrange"u8, range: true, notdef: false);
            else if (input.TryKeyword("beginnotdefchar"u8))
                ReadSection(ref input, count, "endnotdefchar"u8, range: false, notdef: true);
            else
            {
                input.ExpectKeyword("beginnotdefrange"u8);
                ReadSection(ref input, count, "endnotdefrange"u8, range: true, notdef: true);
            }
        }
        NativePdfCMap.ReadTrailer(ref input);
        if (entries.Count == 0 && inherited is null) throw NativePdfStructure.Invalid();
        return new(name, codeSpace, entries, vertical, inherited);

        void ReadSection(ref NativePdfStructureCursor source, int count, scoped ReadOnlySpan<byte> end,
            bool range, bool notdef)
        {
            for (int index = 0; index < count; index++)
            {
                var first = NativePdfCharacterCode.Read(ref source);
                var last = range ? NativePdfCharacterCode.Read(ref source) : first;
                int cid = source.ReadUnsigned();
                if (last.Length != first.Length || last.Value < first.Value || cid > ushort.MaxValue)
                    throw NativePdfStructure.Invalid();
                if (notdef)
                {
                    // A used undefined character requires the compatibility reader's substitution handling.
                    codeSpace.CheckCode(first, budget);
                    codeSpace.CheckCode(last, budget);
                    continue;
                }

                if (last.Value - first.Value > ushort.MaxValue - cid) throw NativePdfStructure.Invalid();
                for (uint code = first.Value; ; code++, cid++)
                {
                    var key = new NativePdfCharacterCode(code, first.Length);
                    codeSpace.CheckCode(key, budget);
                    entries[key] = (ushort)cid;
                    if (code == last.Value) break;
                }
            }
            source.ExpectKeyword(end);
        }
    }
}

internal sealed partial class NativePdfStructure
{
    private const int MaximumCMapDepth = 5;

    private NativePdfCidCMap ReadCidEncoding(NativePdfValueRange value, int depth = 0)
    {
        if (depth >= MaximumCMapDepth) throw Invalid();
        var cursor = Cursor(value.Start, value.End);
        if (cursor.Next == '/')
            return ReadName(value) switch
            {
                "Identity-H" => NativePdfCidCMap.Identity,
                "Identity-V" => NativePdfCidCMap.VerticalIdentity,
                _ => throw Invalid()
            };

        var reference = ReadReference(value);
        var (fields, stream) = ReadObject(reference);
        if (stream is null || fields.TryGetValue("Type", out var type) && ReadName(type) != "CMap")
            throw Invalid();
        int? mode = fields.TryGetValue("WMode", out var writingMode) ? ReadInteger(writingMode) : null;
        if (mode is < 0 or > 1) throw Invalid();
        var inherited = fields.TryGetValue("UseCMap", out var parent) ? ReadCidEncoding(parent, depth + 1) : null;
        var map = NativePdfCidCMap.Read(ReadFontStream(reference), _budget, inherited, mode.HasValue ? mode == 1 : null);
        if (fields.TryGetValue("CMapName", out var name) && ReadName(name) != map.Name) throw Invalid();
        return map;
    }

    private NativePdfUnicodeMap ReadCompositeToUnicode(NativePdfValueRange value, int fixedLength, int depth = 0)
    {
        if (depth >= MaximumCMapDepth) throw Invalid();
        var reference = ReadReference(value);
        var (fields, stream) = ReadObject(reference);
        if (stream is null) throw Invalid();
        var inherited = fields.TryGetValue("UseCMap", out var parent) ? ReadCompositeToUnicode(parent, fixedLength, depth + 1) : null;
        // Some producers record all the Unicode text in marked ActualText spans.
        return NativePdfUnicodeMap.ReadCMap(ReadFontStream(reference), _budget, inherited, fixedLength, allowEmpty: true);
    }
}
