namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeShaper
{
    private readonly record struct LookupFilter(int Flags, int MarkSet, bool IgnoreNonJoiner, bool IgnoreJoiner = false,
        int? Syllable = null);

    private bool ApplyLookup(OpenTypeGlyphLayout layout, int lookupIndex, int index, int depth, out int next)
    {
        next = index + 1;
        if (depth == 8) throw OpenTypeLayoutData.Invalid();
        var data = layout.Data;
        int lookup = layout.Lookup(lookupIndex);
        int type = data.Word(lookup), flags = data.Word(lookup + 2), count = data.Word(lookup + 4);
        if ((flags & 0x00E0) != 0) throw OpenTypeLayoutData.Invalid();
        data.Require(lookup + 6, 2 * count);
        int markSet = (flags & 0x0010) != 0 ? data.Word(lookup + 6 + 2 * count) : -1;
        var filter = new LookupFilter(flags, markSet, IgnoreNonJoiner: layout.Positioning,
            Syllable: _limitToIndicSyllable ? _glyphs[index].Cluster : null);
        if (_glyphs[index].Ignorable || Skip(index, filter)) return false;
        for (int item = 0; item < count; item++)
        {
            Step();
            int subtable = data.Offset(lookup, lookup + 6 + 2 * item), actual = type;
            int extensionType = layout.Positioning ? 9 : 7;
            if (type == extensionType)
            {
                if (data.Word(subtable) != 1) throw OpenTypeLayoutData.Invalid();
                actual = data.Word(subtable + 2);
                if (actual == extensionType) throw OpenTypeLayoutData.Invalid();
                subtable = data.LongOffset(subtable, subtable + 4);
            }

            bool applied = layout.Positioning
                ? ApplyPositioning(layout, actual, subtable, index, depth, filter, out next)
                : ApplySubstitution(layout, actual, subtable, index, depth, filter, out next);
            if (applied) return true;
        }
        return false;
    }

    private bool ApplySubstitution(OpenTypeGlyphLayout layout, int type, int subtable, int index, int depth,
        LookupFilter filter, out int next)
    {
        next = index + 1;
        if (type == 5) return ApplyContextLookup(layout, subtable, index, depth, filter, out next);
        if (type == 6) return ApplyChainedLookup(layout, subtable, index, depth, filter, out next);
        if (type is not (1 or 2 or 4)) throw OpenTypeLayoutData.Invalid();
        var data = layout.Data;
        int format = data.Word(subtable);
        var glyph = _glyphs[index];
        int coverage = data.Coverage(data.Offset(subtable, subtable + 2), glyph.Id);
        if (coverage < 0) return false;
        switch (type)
        {
            case 1:
                glyph.Id = format switch
                {
                    1 => ValidGlyph(unchecked((ushort)(glyph.Id + data.SignedWord(subtable + 4)))),
                    2 when coverage < data.Word(subtable + 4) => ValidGlyph(data.Word(subtable + 6 + coverage * 2)),
                    _ => throw OpenTypeLayoutData.Invalid()
                };
                return true;
            case 2:
                if (format != 1 || coverage >= data.Word(subtable + 4)) throw OpenTypeLayoutData.Invalid();
                int sequence = data.Offset(subtable, subtable + 6 + coverage * 2);
                int length = data.Word(sequence);
                if (length is < 1 or > MaximumContext || _glyphs.Count + length - 1 > MaximumRunLength)
                    throw OpenTypeLayoutData.Invalid();
                data.Require(sequence + 2, length * 2);
                glyph.Id = ValidGlyph(data.Word(sequence + 2));
                var additional = new Glyph[length - 1];
                for (int part = 1; part < length; part++)
                    additional[part - 1] = glyph.CopyWithId(ValidGlyph(data.Word(sequence + 2 + part * 2)));
                if (additional.Length > 0)
                {
                    Step(_glyphs.Count - index);
                    _glyphs.InsertRange(index + 1, additional);
                }
                next = index + length;
                return true;
            case 4:
                if (format != 1 || coverage >= data.Word(subtable + 4)) throw OpenTypeLayoutData.Invalid();
                int candidates = data.Offset(subtable, subtable + 6 + coverage * 2);
                return TryLigature(data, candidates, index, filter, out next);
            default:
                throw OpenTypeLayoutData.Invalid();
        }
    }

    private bool TryLigature(OpenTypeLayoutData data, int table, int index, LookupFilter filter, out int next)
    {
        next = index + 1;
        int count = data.Word(table);
        data.Require(table + 2, 2 * count);
        Span<int> components = stackalloc int[MaximumContext];
        components[0] = index;
        for (int candidate = 0; candidate < count; candidate++)
        {
            Step();
            int ligature = data.Offset(table, table + 2 + candidate * 2);
            int length = data.Word(ligature + 2);
            if (length is < 2 or > MaximumContext) throw OpenTypeLayoutData.Invalid();
            data.Require(ligature + 4, (length - 1) * 2);
            int slot = index, component = 1;
            for (; component < length; component++)
            {
                slot = EligibleAfter(slot, filter);
                if (slot < 0 || _glyphs[slot].Id != data.Word(ligature + 2 + component * 2)) break;
                components[component] = slot;
            }
            if (component != length) continue;
            MergeLigature(components[..length], ValidGlyph(data.Word(ligature)));
            next = slot + 2 - length;
            return true;
        }
        return false;
    }

    private void MergeLigature(ReadOnlySpan<int> components, ushort replacement)
    {
        int cluster = _glyphs[components[0]].Cluster;
        var first = _glyphs[components[0]];
        int bases = 0;
        foreach (int index in components)
        {
            if (_definition.Class(_glyphs[index]) != 3) bases++;
            if ((_glyphs[index].IndicRole & IndicRole.Base) != 0)
                first.IndicRole = _glyphs[index].IndicRole;
        }
        bool joinsBases = bases > 1;
        int ligature = joinsBases ? ++_nextLigature : first.LigatureId;
        int component = 0;
        for (int index = 0; index < components.Length; index++)
        {
            int next = index + 1 < components.Length ? components[index + 1] : components[index] + 1;
            component += Math.Max(1, _glyphs[components[index]].ComponentCount);
            for (int skipped = components[index] + 1; skipped < next; skipped++)
            {
                Step();
                var glyph = _glyphs[skipped];
                glyph.Cluster = cluster;
                if (joinsBases)
                {
                    glyph.LigatureId = ligature;
                    glyph.Component = component;
                }
            }
        }
        int last = components[^1], lastCluster = _glyphs[last].Cluster;
        for (int index = last + 1; index < _glyphs.Count && _glyphs[index].Cluster == lastCluster; index++)
        {
            Step();
            var glyph = _glyphs[index];
            glyph.Cluster = cluster;
            if (joinsBases)
            {
                glyph.LigatureId = ligature;
                glyph.Component = component;
            }
        }
        for (int index = components.Length - 1; index > 0; index--)
        {
            Step(_glyphs.Count - components[index]);
            _glyphs.RemoveAt(components[index]);
        }
        first.Id = replacement;
        if (joinsBases)
        {
            first.LigatureId = ligature;
            first.ComponentCount = component;
        }
    }

    private ushort ValidGlyph(ushort glyph) =>
        glyph > 0 && glyph < face.GlyphCount ? glyph : throw OpenTypeLayoutData.Invalid();

    private int EligibleAfter(int index, LookupFilter filter) => Eligible(index, 1, filter);
    private int EligibleBefore(int index, LookupFilter filter) => Eligible(index, -1, filter);

    private int Eligible(int index, int direction, LookupFilter filter)
    {
        for (int item = index + direction; (uint)item < (uint)_glyphs.Count; item += direction)
        {
            Step();
            if (filter.Syllable is { } syllable && _glyphs[item].Cluster != syllable) break;
            if (!Skip(item, filter)) return item;
        }
        return -1;
    }

    private bool Skip(int index, LookupFilter filter)
    {
        var glyph = _glyphs[index];
        if (glyph.Ignorable && (glyph.Scalar switch
            {
                0x200C => filter.IgnoreNonJoiner,
                0x200D => filter.IgnoreJoiner,
                _ => true
            })) return true;
        return _definition.Skip(glyph, filter.Flags, filter.MarkSet);
    }
}
