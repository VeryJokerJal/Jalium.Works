namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeShaper
{
    private bool ApplyChainedLookup(OpenTypeGlyphLayout layout, int table, int index, int depth, LookupFilter filter, out int next)
    {
        var data = layout.Data;
        int format = data.Word(table);
        next = index + 1;
        Span<int> matched = stackalloc int[MaximumContext];
        if (format == 3)
        {
            if (!MatchChainedRule(data, table, table + 2, index, filter, byCoverage: true, -1, -1, -1,
                matched, out int count, out int actions)) return false;
            next = ApplyContextActions(layout, actions + 2, data.Word(actions), matched[..count], depth);
            return true;
        }
        if (format is not (1 or 2)) throw OpenTypeLayoutData.Invalid();
        int covered = data.Coverage(data.Offset(table, table + 2), _glyphs[index].Id);
        if (covered < 0) return false;
        int backClass = -1, inputClass = -1, aheadClass = -1, sets = table + 4, setIndex = covered;
        if (format == 2)
        {
            backClass = data.Offset(table, table + 4, optional: true);
            inputClass = data.Offset(table, table + 6);
            aheadClass = data.Offset(table, table + 8, optional: true);
            sets = table + 10;
            setIndex = data.GlyphClass(inputClass, _glyphs[index].Id);
        }
        if (setIndex >= data.Word(sets)) return false;
        int set = data.Offset(table, sets + 2 + 2 * setIndex, optional: true);
        if (set < 0) return false;
        int rules = data.Word(set);
        data.Require(set + 2, 2 * rules);
        for (int candidate = 0; candidate < rules; candidate++)
        {
            Step();
            int rule = data.Offset(set, set + 2 + 2 * candidate);
            if (!MatchChainedRule(data, table, rule, index, filter, byCoverage: false, backClass, inputClass, aheadClass,
                matched, out int count, out int actions)) continue;
            next = ApplyContextActions(layout, actions + 2, data.Word(actions), matched[..count], depth);
            return true;
        }
        return false;
    }

    private bool MatchChainedRule(OpenTypeLayoutData data, int table, int rule, int index, LookupFilter filter,
        bool byCoverage, int backClass, int inputClass, int aheadClass, Span<int> matched, out int matchedCount, out int actions)
    {
        matchedCount = 0;
        actions = -1;
        int backCount = data.Word(rule), back = rule + 2;
        int input = back + 2 * backCount;
        int inputCount = data.Word(input), firstInput = input + 2;
        int inCount = byCoverage ? inputCount : inputCount - 1;
        int lookahead = firstInput + 2 * inCount;
        int aheadCount = data.Word(lookahead), ahead = lookahead + 2;
        if (backCount > MaximumContext || inputCount is < 1 or > MaximumContext || aheadCount > MaximumContext)
            throw OpenTypeLayoutData.Invalid();
        actions = ahead + 2 * aheadCount;
        var surrounding = filter with { IgnoreNonJoiner = true, IgnoreJoiner = true };
        int current = index;
        for (int backIndex = 0; backIndex < backCount; backIndex++)
        {
            current = EligibleBefore(current, surrounding);
            if (current < 0 || !Matches(back + 2 * backIndex, current, backClass)) return false;
        }
        current = index;
        matched[0] = index;
        if (byCoverage && !Matches(firstInput, index, -1)) return false;
        int first = byCoverage ? 1 : 0;
        for (int item = first; item < inCount; item++)
        {
            current = EligibleAfter(current, filter);
            if (current < 0 || !Matches(firstInput + 2 * item, current, inputClass)) return false;
            matched[item + (byCoverage ? 0 : 1)] = current;
        }
        for (int item = 0; item < aheadCount; item++)
        {
            current = EligibleAfter(current, surrounding);
            if (current < 0 || !Matches(ahead + 2 * item, current, aheadClass)) return false;
        }
        matchedCount = inputCount;
        return true;

        bool Matches(int field, int glyph, int classes)
        {
            ushort id = _glyphs[glyph].Id;
            ushort expected = data.Word(field);
            if (byCoverage) return data.Coverage(data.Offset(table, field), id) >= 0;
            return (inputClass >= 0 ? data.GlyphClass(classes, id) : id) == expected;
        }
    }

    private bool ApplyContextLookup(OpenTypeGlyphLayout layout, int table, int index, int depth,
        LookupFilter filter, out int next)
    {
        var data = layout.Data;
        int format = data.Word(table);
        next = index + 1;
        Span<int> matched = stackalloc int[MaximumContext];
        if (format == 3)
            return ApplyRule(table + 2, -1, byCoverage: true, matched, out next);
        if (format is not (1 or 2)) throw OpenTypeLayoutData.Invalid();
        int coverage = data.Coverage(data.Offset(table, table + 2), _glyphs[index].Id);
        if (coverage < 0) return false;
        int classes = format == 2 ? data.Offset(table, table + 4) : -1;
        int setIndex = classes >= 0 ? data.GlyphClass(classes, _glyphs[index].Id) : coverage;
        int sets = table + (classes >= 0 ? 6 : 4);
        if (setIndex >= data.Word(sets)) return false;
        int set = data.Offset(table, sets + 2 + 2 * setIndex, optional: true);
        if (set < 0) return false;
        int count = data.Word(set);
        data.Require(set + 2, 2 * count);
        for (int item = 0; item < count; item++)
        {
            Step();
            if (ApplyRule(data.Offset(set, set + 2 + 2 * item), classes, byCoverage: false, matched, out next))
                return true;
        }
        return false;

        bool ApplyRule(int rule, int classTable, bool byCoverage, Span<int> positions, out int after)
        {
            after = index + 1;
            int length = data.Word(rule), count = data.Word(rule + 2);
            if (length is < 1 or > MaximumContext) throw OpenTypeLayoutData.Invalid();
            int first = byCoverage ? 0 : 1;
            int input = rule + 4;
            data.Require(input, 2 * (length - first));
            int current = index;
            positions[0] = current;
            for (int item = first; item < length; item++)
            {
                if (item != 0) current = EligibleAfter(current, filter);
                if (current < 0) return false;
                int field = input + 2 * (item - first);
                ushort id = _glyphs[current].Id;
                bool matches = byCoverage ? data.Coverage(data.Offset(table, field), id) >= 0 :
                    data.Word(field) == (classTable >= 0 ? data.GlyphClass(classTable, id) : id);
                if (!matches) return false;
                positions[item] = current;
            }
            after = ApplyContextActions(layout, input + 2 * (length - first), count, positions[..length], depth);
            return true;
        }
    }

    private int ApplyContextActions(OpenTypeGlyphLayout layout, int records, int count, ReadOnlySpan<int> matched, int depth)
    {
        var data = layout.Data;
        if (count > MaximumContext) throw OpenTypeLayoutData.Invalid();
        data.Require(records, count * 4);
        if (layout.Positioning)
        {
            for (int action = 0; action < count; action++)
            {
                int record = records + action * 4;
                int input = data.Word(record);
                if (input >= matched.Length) throw OpenTypeLayoutData.Invalid();
                _ = ApplyLookup(layout, data.Word(record + 2), matched[input], depth + 1, out _);
            }
            return matched[^1] + 1;
        }
        var slots = new Glyph[matched.Length];
        for (int item = 0; item < slots.Length; item++) slots[item] = _glyphs[matched[item]];
        int start = matched[0], end = matched[^1] + 1;
        for (int action = 0; action < count; action++)
        {
            int record = records + action * 4;
            int input = data.Word(record);
            if (input >= slots.Length) throw OpenTypeLayoutData.Invalid();
            int searchCount = Math.Min(end, _glyphs.Count) - start;
            if (searchCount <= 0) throw OpenTypeLayoutData.Invalid();
            Step(searchCount);
            int position = _glyphs.IndexOf(slots[input], start, searchCount);
            if (position < 0) continue;
            int before = _glyphs.Count;
            _ = ApplyLookup(layout, data.Word(record + 2), position, depth + 1, out _);
            end += _glyphs.Count - before;
        }
        return Math.Clamp(end, start + 1, _glyphs.Count);
    }
}
