using System.Numerics;

namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeShaper
{
    private bool ApplyPositioning(OpenTypeGlyphLayout layout, int type, int table, int index, int depth,
        LookupFilter filter, out int next)
    {
        next = index + 1;
        if (type == 7) return ApplyContextLookup(layout, table, index, depth, filter, out next);
        if (type == 8) return ApplyChainedLookup(layout, table, index, depth, filter, out next);
        if (type is not (1 or 2 or 4 or 5 or 6)) throw OpenTypeLayoutData.Invalid();
        var data = layout.Data;
        int format = data.Word(table);
        int coverage = data.Coverage(data.Offset(table, table + 2), _glyphs[index].Id);
        if (coverage < 0) return false;
        if (type == 1)
        {
            int values = data.Word(table + 4), length = ValueSize(values);
            int record = format switch
            {
                1 => table + 6,
                2 when coverage < data.Word(table + 6) => table + 8 + coverage * length,
                _ => throw OpenTypeLayoutData.Invalid()
            };
            AddValue(data, record, values, _glyphs[index]);
            return true;
        }
        if (type == 2) return ApplyPairPosition(data, table, format, coverage, index, filter, out next);
        if (format != 1) throw OpenTypeLayoutData.Invalid();
        return AttachMark(data, table, type, coverage, index, filter);
    }

    private bool ApplyPairPosition(OpenTypeLayoutData data, int table, int format, int coverage, int index,
        LookupFilter filter, out int next)
    {
        next = index + 1;
        int second = EligibleAfter(index, filter);
        if (second < 0) return false;
        var firstGlyph = _glyphs[index];
        var secondGlyph = _glyphs[second];
        int firstFormat = data.Word(table + 4), secondFormat = data.Word(table + 6);
        int firstSize = ValueSize(firstFormat), pairSize = firstSize + ValueSize(secondFormat);
        int values;
        if (format == 1)
        {
            if (coverage >= data.Word(table + 8)) throw OpenTypeLayoutData.Invalid();
            int pairs = data.Offset(table, table + 10 + 2 * coverage);
            int count = data.Word(pairs);
            int stride = pairSize + 2;
            data.Require(pairs + 2, count * stride);
            int low = 0, high = count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (data.Word(pairs + 2 + mid * stride) < secondGlyph.Id) low = mid + 1;
                else high = mid;
            }
            if (low >= count || data.Word(pairs + 2 + low * stride) != secondGlyph.Id) return false;
            values = pairs + 4 + low * stride;
        }
        else if (format == 2)
        {
            int firstClass = data.GlyphClass(data.Offset(table, table + 8), firstGlyph.Id);
            int secondClass = data.GlyphClass(data.Offset(table, table + 10), secondGlyph.Id);
            int firstCount = data.Word(table + 12), secondCount = data.Word(table + 14);
            long offset = ((long)firstClass * secondCount + secondClass) * pairSize;
            if (firstClass >= firstCount || secondClass >= secondCount || offset > int.MaxValue - table - 16)
                throw OpenTypeLayoutData.Invalid();
            values = table + 16 + (int)offset;
        }
        else throw OpenTypeLayoutData.Invalid();

        AddValue(data, values, firstFormat, firstGlyph);
        AddValue(data, values + firstSize, secondFormat, secondGlyph);
        if (secondFormat != 0) next = second + 1;
        return true;
    }

    private static int ValueSize(int format)
    {
        if ((format & ~0xFF) != 0) throw OpenTypeLayoutData.Invalid();
        return 2 * BitOperations.PopCount((uint)format);
    }

    private static void AddValue(OpenTypeLayoutData data, int offset, int format, Glyph glyph)
    {
        data.Require(offset, ValueSize(format));
        if ((format & 1) != 0)
        {
            glyph.XOffset = checked(glyph.XOffset + data.SignedWord(offset));
            offset += 2;
        }
        if ((format & 2) != 0)
        {
            glyph.YOffset = checked(glyph.YOffset + data.SignedWord(offset));
            offset += 2;
        }
        if ((format & 4) != 0) glyph.Advance = checked(glyph.Advance + data.SignedWord(offset));
        // This is a horizontal design-unit run. Device deltas have no ppem to apply to.
    }

    private bool AttachMark(OpenTypeLayoutData data, int table, int type, int coverage, int index, LookupFilter filter)
    {
        int parent = EligibleBefore(index, type == 6 ? filter with { Flags = filter.Flags & ~0x000E } : filter);
        if (type != 6)
            while (parent >= 0 && _definition.Class(_glyphs[parent]) == 3) parent = EligibleBefore(parent, filter);
        if (parent < 0) return false;
        var glyph = _glyphs[index];
        var previous = _glyphs[parent];
        if (type == 6 && (_definition.Class(previous) != 3 ||
            glyph.LigatureId != previous.LigatureId || glyph.Component != previous.Component)) return false;
        int basis = data.Coverage(data.Offset(table, table + 4), previous.Id);
        if (basis < 0) return false;
        int classCount = data.Word(table + 6);
        int marks = data.Offset(table, table + 8), bases = data.Offset(table, table + 10);
        if (coverage >= data.Word(marks) || basis >= data.Word(bases)) throw OpenTypeLayoutData.Invalid();
        int record = marks + 2 + 4 * coverage;
        int markClass = data.Word(record);
        if (markClass >= classCount) throw OpenTypeLayoutData.Invalid();
        int childAnchor = data.Offset(marks, record + 2);
        int parentAnchor;
        if (type == 5)
        {
            int ligature = data.Offset(bases, bases + 2 + 2 * basis);
            int components = data.Word(ligature);
            if (components is < 1 or > MaximumContext) throw OpenTypeLayoutData.Invalid();
            int chosen = previous.LigatureId != 0 && previous.LigatureId == glyph.LigatureId && glyph.Component > 0
                ? Math.Min(components, glyph.Component) - 1 : components - 1;
            parentAnchor = data.Offset(ligature, ligature + 2 + 2 * (chosen * classCount + markClass), optional: true);
        }
        else
        {
            long entry = ((long)basis * classCount + markClass) * 2;
            if (entry > int.MaxValue - bases - 2) throw OpenTypeLayoutData.Invalid();
            parentAnchor = data.Offset(bases, bases + 2 + (int)entry, optional: true);
        }
        if (parentAnchor < 0) return false;
        var child = ReadAnchor(data, childAnchor);
        var anchor = ReadAnchor(data, parentAnchor);
        glyph.MarkParent = parent;
        glyph.XOffset = anchor.X - child.X;
        glyph.YOffset = anchor.Y - child.Y;
        return true;
    }

    private static (short X, short Y) ReadAnchor(OpenTypeLayoutData data, int anchor)
    {
        int format = data.Word(anchor);
        if (format is < 1 or > 3) throw OpenTypeLayoutData.Invalid();
        data.Require(anchor, format switch { 2 => 8, 3 => 10, _ => 6 });
        return (data.SignedWord(anchor + 2), data.SignedWord(anchor + 4));
    }

    private void ApplyLegacyKerning(OpenTypeLayoutData data)
    {
        if (data.IsEmpty) return;
        if (data.Word(0) != 0) throw OpenTypeLayoutData.Invalid();
        int tables = data.Word(2), subtable = 4;
        for (int index = 0; index < tables; index++)
        {
            Step();
            int size = data.Word(subtable + 2), coverage = data.Word(subtable + 4);
            if (size < 6) throw OpenTypeLayoutData.Invalid();
            data.Require(subtable, size);
            if ((coverage & 1) != 0)
            {
                if (coverage != 1) throw OpenTypeLayoutData.Invalid();
                int count = data.Word(subtable + 6), pairs = subtable + 14;
                if (count * 6 > size - 14) throw OpenTypeLayoutData.Invalid();
                for (int pair = 1; pair < _glyphs.Count; pair++)
                {
                    Step();
                    var left = _glyphs[pair - 1];
                    var right = _glyphs[pair];
                    if (_definition.Class(left) == 3 || _definition.Class(right) == 3) continue;
                    uint key = ((uint)left.Id << 16) | right.Id;
                    int low = 0, high = count;
                    while (low < high)
                    {
                        int mid = low + (high - low) / 2;
                        if (data.Long(pairs + 6 * mid) < key) low = mid + 1;
                        else high = mid;
                    }
                    if (low < count && data.Long(pairs + 6 * low) == key)
                    {
                        int value = data.SignedWord(pairs + 6 * low + 4);
                        // Split the legacy pair adjustment across the two design advances.
                        int leading = value >> 1, trailing = value - leading;
                        left.Advance += leading;
                        right.Advance += trailing;
                        right.XOffset += trailing;
                    }
                }
            }
            subtable += size;
        }
    }
}
