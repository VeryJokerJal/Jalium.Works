using System.Text;

namespace Jalium.Works.Output;

/// <summary>Resolves paragraph levels and reorders wrapped lines according to Unicode UAX #9.</summary>
internal sealed partial class UnicodeBidi
{
    internal const byte AutomaticParagraphLevel = 2;
    private const byte MaximumExplicitLevel = 125;
    private readonly BidiUnit[] _units;
    private readonly int _length;

    internal readonly record struct VisualRun(int Start, int Length, bool RightToLeft);

    private enum BidiClass : byte
    {
        L, R, AL, EN, ES, ET, AN, CS, NSM, BN, B, S, WS, ON, LRE, LRO, RLE, RLO, PDF, LRI, RLI, FSI, PDI
    }

    private struct BidiUnit(int scalar, int offset, BidiClass type)
    {
        internal readonly int Scalar = scalar;
        internal readonly int Offset = offset;
        internal readonly BidiClass OriginalType = type;
        internal BidiClass Type = type;
        internal int MatchingPdi = -1;
        internal byte Embedding, Resolved, ParagraphLevel;
    }

    private UnicodeBidi(string text, byte requestedLevel)
    {
        _length = text.Length;
        _units = new BidiUnit[_length];
        int count = 0, offset = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            _units[count++] = new(rune.Value, offset, ClassForScalar(rune.Value));
            offset += rune.Utf16SequenceLength;
        }
        if (count != _units.Length) Array.Resize(ref _units, count);

        Levels = new byte[_length];
        byte[] paragraphLevels = new byte[count];
        for (int first = 0; first < count;)
        {
            int end = ParagraphEnd(first, count);
            var paragraph = _units.AsSpan(first, end - first);
            MatchIsolates(paragraph);
            byte level = requestedLevel == AutomaticParagraphLevel ? FirstStrongLevel(paragraph) : requestedLevel;
            ResolveParagraph(paragraph, level);
            var adjusted = paragraphLevels.AsSpan(first, paragraph.Length);
            AssignLineLevels(paragraph, adjusted);
            for (int index = first; index < end; index++)
                Levels.AsSpan(_units[index].Offset, CodeUnitOffset(index + 1) - _units[index].Offset).Fill(paragraphLevels[index]);
            first = end;
        }
    }

    internal byte[] Levels { get; }
    internal bool ParagraphRightToLeft => _units[0].ParagraphLevel == 1;

    internal static UnicodeBidi? OpenIfBidirectional(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value >= 0x590 && ClassForScalar(rune.Value) is BidiClass.R or BidiClass.AL or BidiClass.AN
                or BidiClass.RLE or BidiClass.RLO or BidiClass.RLI)
                return Open(text);
        return null;
    }

    internal static UnicodeBidi? Open(string text, byte paragraphLevel = AutomaticParagraphLevel)
    {
        if (paragraphLevel > AutomaticParagraphLevel) throw new ArgumentOutOfRangeException(nameof(paragraphLevel));
        return text.Length == 0 ? null : new(text, paragraphLevel);
    }

    internal VisualRun[] LineRuns(int start, int end)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        if (end < start || end > _length) throw new ArgumentOutOfRangeException(nameof(end));
        if (start == end) return [];
        int first = FindUnitContaining(start), limit = FindUnitContaining(end - 1) + 1;
        byte[] levels = new byte[limit - first];
        var runs = new List<(byte Level, VisualRun Run)>();
        for (int from = first; from < limit;)
        {
            int to = ParagraphEnd(from, limit);
            var line = levels.AsSpan(0, to - from);
            AssignLineLevels(_units.AsSpan(from, line.Length), line);
            int firstRun = runs.Count, max = 0, lowestOdd = byte.MaxValue;
            for (int runStart = 0; runStart < line.Length;)
            {
                byte level = line[runStart];
                int runEnd = runStart + 1;
                while (runEnd < line.Length && line[runEnd] == level) runEnd++;
                int source = Math.Max(_units[from + runStart].Offset, start);
                int extentEnd = Math.Min(CodeUnitOffset(from + runEnd), end);
                bool rtl = (level & 1) != 0;
                runs.Add((level, new(source, extentEnd - source, rtl)));
                max = Math.Max(max, level);
                if (rtl) lowestOdd = Math.Min(lowestOdd, level);
                runStart = runEnd;
            }
            ReorderRuns(runs, firstRun, max, lowestOdd);
            from = to;
        }
        return runs.Select(run => run.Run).ToArray();
    }

    private int ParagraphEnd(int first, int limit)
    {
        int end = first;
        while (end < limit)
            if (_units[end++].OriginalType == BidiClass.B) break;
        return end;
    }

    private int CodeUnitOffset(int index) => index < _units.Length ? _units[index].Offset : _length;

    private int FindUnitContaining(int offset)
    {
        int low = 0, high = _units.Length;
        while (low + 1 < high)
        {
            int mid = low + (high - low) / 2;
            if (_units[mid].Offset <= offset) low = mid;
            else high = mid;
        }
        return low;
    }

    // L1 applies at each wrap. Breaks use the original classes and the paragraph's base level.
    private static void AssignLineLevels(ReadOnlySpan<BidiUnit> units, Span<byte> levels)
    {
        byte paragraphLevel = units[0].ParagraphLevel;
        int whitespace = -1;
        for (int index = 0; index < units.Length; index++)
        {
            levels[index] = units[index].Resolved;
            BidiClass type = units[index].OriginalType;
            if (type is BidiClass.B or BidiClass.S)
            {
                int from = whitespace >= 0 ? whitespace : index;
                levels[from..(index + 1)].Fill(paragraphLevel);
                whitespace = -1;
            }
            else if (type is BidiClass.WS or BidiClass.PDI || IsIsolate(type) || RemovedByX9(type))
            {
                if (whitespace < 0) whitespace = index;
            }
            else whitespace = -1;
        }
        if (whitespace >= 0) levels[whitespace..].Fill(paragraphLevel);
    }

    // L2 reverses sequences of equal or higher level. A run retains its UTF-16 extent.
    private static void ReorderRuns(List<(byte Level, VisualRun Run)> runs, int first, int maximumLevel, int lowestOdd)
    {
        for (int level = maximumLevel; level >= lowestOdd; level--)
        {
            for (int index = first; index < runs.Count;)
            {
                if (runs[index].Level < level)
                {
                    index++;
                    continue;
                }
                int start = index++;
                while (index < runs.Count && runs[index].Level >= level) index++;
                runs.Reverse(start, index - start);
            }
        }
    }

    private static bool IsIsolate(BidiClass type) =>
        type is BidiClass.LRI or BidiClass.RLI or BidiClass.FSI;

    private static bool RemovedByX9(BidiClass type) =>
        type is BidiClass.LRE or BidiClass.RLE or BidiClass.LRO or BidiClass.RLO or BidiClass.PDF or BidiClass.BN;

    private static BidiClass Direction(int level) => (level & 1) != 0 ? BidiClass.R : BidiClass.L;
}
