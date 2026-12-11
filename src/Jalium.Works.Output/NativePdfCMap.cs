namespace Jalium.Works.Output;

internal readonly record struct NativePdfCharacterCode(uint Value, int Length)
{
    internal static NativePdfCharacterCode Read(ref NativePdfStructureCursor input)
    {
        Span<byte> bytes = stackalloc byte[4];
        int length = input.ReadHexString(bytes);
        if (length == 0) throw NativePdfStructure.Invalid();
        uint value = 0;
        foreach (byte digit in bytes[..length]) value = (value << 8) | digit;
        return new(value, length);
    }
}

internal readonly record struct NativePdfCodeRange(NativePdfCharacterCode First, uint Last)
{
    internal static NativePdfCodeRange Read(ref NativePdfStructureCursor input)
    {
        var first = NativePdfCharacterCode.Read(ref input);
        var last = NativePdfCharacterCode.Read(ref input);
        if (first.Length != last.Length || last.Value < first.Value) throw NativePdfStructure.Invalid();
        return new(first, last.Value);
    }

    internal bool Contains(NativePdfCharacterCode code)
    {
        if (code.Length != First.Length) return false;
        // Each byte has its own lower and upper bound in a codespace range.
        for (int shift = 0; shift < code.Length * 8; shift += 8)
        {
            byte digit = (byte)(code.Value >> shift);
            if (digit < (byte)(First.Value >> shift) || digit > (byte)(Last >> shift)) return false;
        }
        return true;
    }

    internal bool Overlaps(NativePdfCodeRange other)
    {
        int sharedLength = Math.Min(First.Length, other.First.Length);
        for (int index = 1; index <= sharedLength; index++)
        {
            int shift = (First.Length - index) * 8, otherShift = (other.First.Length - index) * 8;
            if ((byte)(First.Value >> shift) > (byte)(other.Last >> otherShift) ||
                (byte)(other.First.Value >> otherShift) > (byte)(Last >> shift)) return false;
        }
        return true;
    }
}

internal sealed class NativePdfCodeSpace(NativePdfCodeRange[] ranges, int fixedLength = 0)
{
    private readonly NativePdfCodeRange[] _ranges = ranges;

    internal static NativePdfCodeSpace SingleByte { get; } = new([new(new(0, 1), byte.MaxValue)]);
    internal static NativePdfCodeSpace Identity { get; } = new([new(new(0, 2), ushort.MaxValue)]);

    internal static NativePdfCodeSpace Read(ref NativePdfStructureCursor input, NativePdfReadBudget budget,
        NativePdfCodeSpace? inherited = null, int fixedLength = 0)
    {
        var ranges = new List<NativePdfCodeRange>();
        while (input.Next is >= (byte)'0' and <= (byte)'9')
        {
            var lookahead = input;
            int count = lookahead.ReadUnsigned();
            if (!lookahead.TryKeyword("begincodespacerange"u8)) break;
            input = lookahead;
            NativePdfCMap.CheckCount(count);
            for (int index = 0; index < count; index++)
                Add(NativePdfCodeRange.Read(ref input));
            input.ExpectKeyword("endcodespacerange"u8);
        }

        if (ranges.Count == 0) return inherited ?? throw NativePdfStructure.Invalid();
        if (inherited is not null)
            foreach (var range in inherited._ranges)
                if (!ranges.Contains(range)) Add(range);
        return new(ranges.ToArray(), fixedLength);

        void Add(NativePdfCodeRange range)
        {
            if (fixedLength == 0 ? !range.Contains(range.First) : range.First.Length != fixedLength)
                throw NativePdfStructure.Invalid();
            foreach (var previous in ranges)
            {
                budget.Read();
                bool overlaps = fixedLength == 0 ? previous.Overlaps(range)
                    : previous.First.Value <= range.Last && range.First.Value <= previous.Last;
                if (overlaps) throw NativePdfStructure.Invalid();
            }
            ranges.Add(range);
        }
    }

    internal bool HasCodeLength(int length) => Array.TrueForAll(_ranges, range => range.First.Length == length);

    internal void CheckCode(NativePdfCharacterCode code, NativePdfReadBudget budget)
    {
        if (!Contains(code, budget)) throw NativePdfStructure.Invalid();
    }

    internal NativePdfCharacterCode ReadCode(ReadOnlySpan<byte> bytes, NativePdfReadBudget budget)
    {
        uint value = 0;
        for (int length = 1; length <= Math.Min(bytes.Length, 4); length++)
        {
            value = (value << 8) | bytes[length - 1];
            var code = new NativePdfCharacterCode(value, length);
            if (Contains(code, budget)) return code;
        }
        throw NativePdfStructure.Invalid();
    }

    private bool Contains(NativePdfCharacterCode code, NativePdfReadBudget budget)
    {
        foreach (var range in _ranges)
        {
            budget.Read();
            // PDF producers may write a numeric ToUnicode range for fixed-length source codes.
            // Character boundaries for these fonts already come from the font encoding.
            if (fixedLength == 0 ? range.Contains(code)
                : code.Length == fixedLength && code.Value >= range.First.Value && code.Value <= range.Last) return true;
        }
        return false;
    }
}

internal static class NativePdfCMap
{
    internal static string ReadHeader(ref NativePdfStructureCursor input, int type, string? inheritedName) =>
        ReadHeader(ref input, type, inheritedName, out _);

    internal static string ReadHeader(ref NativePdfStructureCursor input, int type, string? inheritedName, out bool? isVertical)
    {
        isVertical = null;
        ExpectName(ref input, "CIDInit");
        ExpectName(ref input, "ProcSet");
        input.ExpectKeyword("findresource"u8);
        input.ExpectKeyword("begin"u8);
        if (input.ReadUnsigned() is < 1 or > 64) throw NativePdfStructure.Invalid();
        input.ExpectKeyword("dict"u8);
        input.ExpectKeyword("begin"u8);
        input.ExpectKeyword("begincmap"u8);
        string? name = null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (input.Next == '/')
        {
            string key = input.ReadName();
            if (input.TryKeyword("usecmap"u8))
            {
                if (key != inheritedName || !keys.Add("usecmap")) throw NativePdfStructure.Invalid();
                continue;
            }
            if (!keys.Add(key)) throw NativePdfStructure.Invalid();
            switch (key)
            {
                case "CIDSystemInfo":
                    if (input.AtDictionary) input.SkipValue();
                    else ReadSystemInfo(ref input);
                    break;
                case "CMapName":
                    name = input.ReadName();
                    break;
                case "CMapType":
                    if (input.ReadUnsigned() != type) throw NativePdfStructure.Invalid();
                    break;
                case "WMode":
                    int mode = input.ReadUnsigned();
                    if (mode is not (0 or 1)) throw NativePdfStructure.Invalid();
                    isVertical = mode == 1;
                    break;
                case "CMapVersion" or "UIDOffset" or "XUID" or "UniqueID":
                    input.SkipValue();
                    break;
                default:
                    throw NativePdfStructure.Invalid();
            }
            input.ExpectKeyword("def"u8);
        }
        return name is { Length: > 0 } && keys.Contains("CMapType") ? name : throw NativePdfStructure.Invalid();
    }

    internal static void ReadTrailer(ref NativePdfStructureCursor input)
    {
        input.ExpectKeyword("CMapName"u8);
        input.ExpectKeyword("currentdict"u8);
        ExpectName(ref input, "CMap");
        input.ExpectKeyword("defineresource"u8);
        input.ExpectKeyword("pop"u8);
        input.ExpectKeyword("end"u8);
        input.ExpectKeyword("end"u8);
        if (!input.AtEnd) throw NativePdfStructure.Invalid();
    }

    internal static void CheckCount(int count)
    {
        if (count is < 1 or > 100) throw NativePdfStructure.Invalid();
    }

    private static void ReadSystemInfo(ref NativePdfStructureCursor input)
    {
        if (input.ReadUnsigned() != 3) throw NativePdfStructure.Invalid();
        input.ExpectKeyword("dict"u8);
        input.ExpectKeyword("dup"u8);
        input.ExpectKeyword("begin"u8);
        for (int index = 0; index < 3; index++)
        {
            if (input.ReadName() is not ("Registry" or "Ordering" or "Supplement")) throw NativePdfStructure.Invalid();
            input.SkipValue();
            input.ExpectKeyword("def"u8);
        }
        input.ExpectKeyword("end"u8);
    }

    private static void ExpectName(ref NativePdfStructureCursor input, string name)
    {
        if (input.ReadName() != name) throw NativePdfStructure.Invalid();
    }
}
