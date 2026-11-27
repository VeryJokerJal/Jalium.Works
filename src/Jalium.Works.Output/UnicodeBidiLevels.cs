namespace Jalium.Works.Output;

internal sealed partial class UnicodeBidi
{
    private readonly record struct DirectionalStatus(byte Level, BidiClass Override, bool Isolate = false);
    private readonly record struct EmbeddingRun(int Start, int Next = -1, bool HasPrevious = false);

    private static void MatchIsolates(Span<BidiUnit> paragraph)
    {
        var open = new Stack<int>();
        for (int index = 0; index < paragraph.Length; index++)
        {
            var type = paragraph[index].OriginalType;
            if (IsIsolate(type)) open.Push(index);
            else if (type == BidiClass.PDI && open.TryPop(out int start)) paragraph[start].MatchingPdi = index;
        }
    }

    // P2 and P3 also determine the direction inside an FSI.
    private static byte FirstStrongLevel(ReadOnlySpan<BidiUnit> paragraph, int start = 0, int end = -1)
    {
        if (end < 0) end = paragraph.Length;
        for (int index = start; index < end; index++)
        {
            ref readonly var unit = ref paragraph[index];
            if (unit.OriginalType == BidiClass.L) return 0;
            if (unit.OriginalType is BidiClass.R or BidiClass.AL) return 1;
            if (!IsIsolate(unit.OriginalType)) continue;
            if (unit.MatchingPdi < 0) break;
            index = unit.MatchingPdi;
        }
        return 0;
    }

    private static void ResolveParagraph(Span<BidiUnit> paragraph, byte paragraphLevel)
    {
        AssignExplicitLevels(paragraph, paragraphLevel);
        ResolveIsolatingRunSequences(paragraph, paragraphLevel);
        byte previous = paragraphLevel;
        foreach (ref var unit in paragraph)
        {
            unit.ParagraphLevel = paragraphLevel;
            // UAX #9 §5.2 keeps invisible controls at UTF-16 positions used by shaping and layout.
            if (RemovedByX9(unit.OriginalType)) unit.Resolved = previous;
            previous = unit.Resolved;
        }
    }

    // X1–X8. Embedding and isolate overflow counts prevent unmatched controls from unwinding valid entries.
    private static void AssignExplicitLevels(Span<BidiUnit> paragraph, byte paragraphLevel)
    {
        Span<DirectionalStatus> stack = stackalloc DirectionalStatus[MaximumExplicitLevel + 1];
        stack[0] = new(paragraphLevel, BidiClass.ON);
        int top = 0, overflowIsolates = 0, overflowEmbeddings = 0, validIsolates = 0;
        for (int index = 0; index < paragraph.Length; index++)
        {
            ref var unit = ref paragraph[index];
            var status = stack[top];
            unit.Embedding = status.Level;
            switch (unit.OriginalType)
            {
                case BidiClass.RLE:
                case BidiClass.LRE:
                case BidiClass.RLO:
                case BidiClass.LRO:
                {
                    bool rtl = unit.OriginalType is BidiClass.RLE or BidiClass.RLO;
                    byte next = NextLevel(status.Level, rtl);
                    if (next <= MaximumExplicitLevel && overflowIsolates == 0 && overflowEmbeddings == 0)
                    {
                        var overrideType = unit.OriginalType switch
                        {
                            BidiClass.RLO => BidiClass.R,
                            BidiClass.LRO => BidiClass.L,
                            _ => BidiClass.ON
                        };
                        stack[++top] = new(next, overrideType);
                    }
                    else if (overflowIsolates == 0) overflowEmbeddings++;
                    break;
                }
                case BidiClass.RLI:
                case BidiClass.LRI:
                case BidiClass.FSI:
                {
                    bool rtl = unit.OriginalType == BidiClass.RLI || unit.OriginalType == BidiClass.FSI &&
                        FirstStrongLevel(paragraph, index + 1, unit.MatchingPdi) == 1;
                    if (status.Override != BidiClass.ON) unit.Type = status.Override;
                    byte next = NextLevel(status.Level, rtl);
                    if (next <= MaximumExplicitLevel && overflowIsolates == 0 && overflowEmbeddings == 0)
                    {
                        stack[++top] = new(next, BidiClass.ON, Isolate: true);
                        validIsolates++;
                    }
                    else overflowIsolates++;
                    break;
                }
                case BidiClass.PDI:
                    if (overflowIsolates > 0) overflowIsolates--;
                    else if (validIsolates > 0)
                    {
                        overflowEmbeddings = 0;
                        while (!stack[top].Isolate) top--;
                        top--;
                        validIsolates--;
                    }
                    unit.Embedding = stack[top].Level;
                    if (stack[top].Override != BidiClass.ON) unit.Type = stack[top].Override;
                    break;
                case BidiClass.PDF:
                    if (overflowIsolates > 0) break;
                    if (overflowEmbeddings > 0) overflowEmbeddings--;
                    else if (top > 0 && !status.Isolate) top--;
                    break;
                case BidiClass.B:
                    unit.Embedding = paragraphLevel;
                    break;
                default:
                    if (unit.OriginalType != BidiClass.BN && status.Override != BidiClass.ON) unit.Type = status.Override;
                    break;
            }
        }

        static byte NextLevel(byte current, bool rtl) => (byte)(rtl ? (current + 1) | 1 : (current + 2) & ~1);
    }

    // X9 leaves explicit controls out of the level runs. X10 links valid isolates to their PDI runs.
    private static void ResolveIsolatingRunSequences(Span<BidiUnit> paragraph, byte paragraphLevel)
    {
        var active = new int[paragraph.Length];
        var runForUnit = new int[paragraph.Length];
        var runs = new List<EmbeddingRun>();
        int count = 0, previousLevel = -1;
        for (int index = 0; index < paragraph.Length; index++)
        {
            ref readonly var unit = ref paragraph[index];
            if (RemovedByX9(unit.OriginalType)) continue;
            if (unit.Embedding != previousLevel)
            {
                previousLevel = unit.Embedding;
                runs.Add(new(count));
            }
            runForUnit[index] = runs.Count - 1;
            active[count++] = index;
        }

        for (int index = 0; index < runs.Count; index++)
        {
            ref readonly var last = ref paragraph[active[EndOfRun(index) - 1]];
            int pdi = last.MatchingPdi;
            if (pdi < 0 || last.Embedding != paragraph[pdi].Embedding) continue;
            int following = runForUnit[pdi];
            if (following > index && active[runs[following].Start] == pdi)
            {
                runs[index] = runs[index] with { Next = following };
                runs[following] = runs[following] with { HasPrevious = true };
            }
        }

        int[]? linked = null;
        for (int index = 0; index < runs.Count; index++)
        {
            var run = runs[index];
            if (run.HasPrevious) continue;
            var sequence = active.AsSpan(run.Start, EndOfRun(index) - run.Start);
            int lastRun = index;
            if (run.Next >= 0)
            {
                linked ??= new int[count];
                int size = 0;
                for (int next = index; next >= 0; next = runs[next].Next)
                {
                    int start = runs[next].Start;
                    var part = active.AsSpan(start, EndOfRun(next) - start);
                    part.CopyTo(linked.AsSpan(size));
                    size += part.Length;
                    lastRun = next;
                }
                sequence = linked.AsSpan(0, size);
            }
            int level = paragraph[sequence[0]].Embedding;
            int before = run.Start > 0 ? paragraph[active[run.Start - 1]].Embedding : paragraphLevel;
            int afterIndex = EndOfRun(lastRun);
            int after = afterIndex == count || IsIsolate(paragraph[sequence[^1]].OriginalType)
                ? paragraphLevel : paragraph[active[afterIndex]].Embedding;
            var sos = Direction(Math.Max(level, before));
            var eos = Direction(Math.Max(level, after));
            ResolveWeakTypes(paragraph, sequence, sos);
            ResolveBracketPairs(paragraph, sequence, Direction(level), sos);
            ResolveNeutralTypes(paragraph, sequence, Direction(level), sos, eos);
            foreach (int unitIndex in sequence)
            {
                ref var unit = ref paragraph[unitIndex];
                int extra = unit.Type switch
                {
                    BidiClass.L => level & 1,
                    BidiClass.R => 1 - (level & 1),
                    _ => 2 - (level & 1)
                };
                unit.Resolved = (byte)(level + extra);
            }
        }

        int EndOfRun(int index) => index + 1 < runs.Count ? runs[index + 1].Start : count;
    }

    private static void ResolveWeakTypes(Span<BidiUnit> paragraph, ReadOnlySpan<int> sequence, BidiClass sos)
    {
        BidiClass preceding = sos;
        foreach (int index in sequence) // W1
        {
            ref var unit = ref paragraph[index];
            if (unit.Type == BidiClass.NSM)
                unit.Type = IsIsolate(preceding) || preceding == BidiClass.PDI ? BidiClass.ON : preceding;
            preceding = unit.Type;
        }

        BidiClass strong = sos;
        foreach (int index in sequence) // W2
        {
            ref var type = ref paragraph[index].Type;
            if (type == BidiClass.EN && strong == BidiClass.AL) type = BidiClass.AN;
            if (type is BidiClass.L or BidiClass.R or BidiClass.AL) strong = type;
        }
        foreach (int index in sequence) // W3
            if (paragraph[index].Type == BidiClass.AL) paragraph[index].Type = BidiClass.R;

        for (int index = 1; index + 1 < sequence.Length; index++) // W4
        {
            ref var type = ref paragraph[sequence[index]].Type;
            if (type is not (BidiClass.ES or BidiClass.CS)) continue;
            var left = paragraph[sequence[index - 1]].Type;
            var right = paragraph[sequence[index + 1]].Type;
            if (left == right && (left == BidiClass.EN || left == BidiClass.AN && type == BidiClass.CS))
                type = left;
        }

        for (int index = 0; index < sequence.Length;) // W5
        {
            if (paragraph[sequence[index]].Type != BidiClass.ET)
            {
                index++;
                continue;
            }
            int start = index++;
            while (index < sequence.Length && paragraph[sequence[index]].Type == BidiClass.ET) index++;
            if (start > 0 && paragraph[sequence[start - 1]].Type == BidiClass.EN ||
                index < sequence.Length && paragraph[sequence[index]].Type == BidiClass.EN)
                foreach (int digit in sequence[start..index]) paragraph[digit].Type = BidiClass.EN;
        }

        strong = sos;
        foreach (int index in sequence) // W6 and W7
        {
            ref var type = ref paragraph[index].Type;
            if (type is BidiClass.ES or BidiClass.ET or BidiClass.CS) type = BidiClass.ON;
            if (type is BidiClass.L or BidiClass.R) strong = type;
            else if (type == BidiClass.EN && strong == BidiClass.L) type = BidiClass.L;
        }
    }

    private static void ResolveNeutralTypes(Span<BidiUnit> paragraph, ReadOnlySpan<int> sequence,
        BidiClass embedding, BidiClass sos, BidiClass eos)
    {
        BidiClass before = sos;
        for (int index = 0; index < sequence.Length;)
        {
            var current = StrongDirection(paragraph[sequence[index]].Type);
            if (current != BidiClass.ON)
            {
                before = current;
                index++;
                continue;
            }
            int start = index++;
            BidiClass after = eos;
            while (index < sequence.Length)
            {
                after = StrongDirection(paragraph[sequence[index]].Type);
                if (after != BidiClass.ON) break;
                index++;
            }
            if (index == sequence.Length) after = eos;
            var resolved = before == after ? before : embedding;
            foreach (int neutral in sequence[start..index]) paragraph[neutral].Type = resolved;
        }
    }

    private static BidiClass StrongDirection(BidiClass type) => type switch
    {
        BidiClass.L => BidiClass.L,
        BidiClass.R or BidiClass.EN or BidiClass.AN => BidiClass.R,
        _ => BidiClass.ON
    };

    private static void ResolveBracketPairs(Span<BidiUnit> paragraph, ReadOnlySpan<int> sequence, BidiClass embedding, BidiClass sos)
    {
        Span<(int CloseScalar, int Position)> stack = stackalloc (int, int)[63];
        List<(int Open, int Close)>? pairs = null;
        int depth = 0;
        for (int index = 0; index < sequence.Length; index++) // BD14–BD16
        {
            ref readonly var unit = ref paragraph[sequence[index]];
            if (unit.Type != BidiClass.ON || !TryGetBracket(unit.Scalar, out int pair, out bool opening)) continue;
            if (opening)
            {
                if (depth == stack.Length) return;
                stack[depth++] = (CanonicalClose(pair), index);
                continue;
            }
            int close = CanonicalClose(unit.Scalar);
            for (int entry = depth - 1; entry >= 0; entry--)
            {
                if (stack[entry].CloseScalar != close) continue;
                (pairs ??= []).Add((stack[entry].Position, index));
                depth = entry;
                break;
            }
        }
        if (pairs is null) return;
        pairs.Sort(static (left, right) => left.Open.CompareTo(right.Open));

        BidiClass previous = sos;
        int checkedBefore = 0;
        foreach (var pair in pairs) // N0
        {
            while (checkedBefore < pair.Open)
            {
                var direction = StrongDirection(paragraph[sequence[checkedBefore++]].Type);
                if (direction != BidiClass.ON) previous = direction;
            }
            var inside = BidiClass.ON;
            foreach (int index in sequence[(pair.Open + 1)..pair.Close])
            {
                var direction = StrongDirection(paragraph[index].Type);
                if (direction == BidiClass.ON) continue;
                inside = direction;
                if (direction == embedding) break;
            }
            if (inside == BidiClass.ON) continue;
            var resolved = inside == embedding ? embedding : previous;
            SetBracketAndMarks(paragraph, sequence, pair.Open, resolved);
            SetBracketAndMarks(paragraph, sequence, pair.Close, resolved);
        }

        static int CanonicalClose(int scalar) => scalar == 0x232A ? 0x3009 : scalar;
    }

    private static void SetBracketAndMarks(Span<BidiUnit> paragraph, ReadOnlySpan<int> sequence, int index, BidiClass direction)
    {
        paragraph[sequence[index]].Type = direction;
        for (int next = index + 1; next < sequence.Length && paragraph[sequence[next]].OriginalType == BidiClass.NSM; next++)
            paragraph[sequence[next]].Type = direction;
    }
}
