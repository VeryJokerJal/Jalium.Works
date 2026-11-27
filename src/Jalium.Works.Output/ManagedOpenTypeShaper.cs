using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Output;

internal enum OpenTypeShapingScript
{
    Common, Latin, Hebrew, Arabic, Devanagari, Bengali, Gurmukhi, Gujarati, Tamil, Thai, Lao
}

internal readonly record struct OpenTypeShapedGlyph(ushort Id, int Cluster, int Advance, int XOffset, int YOffset);

/// <summary>Shapes supported horizontal runs from the font's own OpenType layout tables.</summary>
internal sealed partial class ManagedOpenTypeShaper(ManagedOpenTypeFace face, bool rightToLeft, CancellationToken token)
{
    private const int MaximumRunLength = 8192;
    private const int MaximumLayoutSteps = 2_000_000;
    private const int MaximumContext = 64;
    private readonly GlyphDefinition _definition = new(face.GetTable(Tag("GDEF"u8)));
    private readonly List<Glyph> _glyphs = [];
    private int _steps, _nextLigature;

    private enum JoiningClass : byte { NonJoining, Right, Left, Dual, Causing, Transparent }
    private enum JoiningForm : byte { None, Isolated, Final, Medial, Initial }

    private sealed class Glyph(ushort id, int scalar, int cluster, bool mark, bool ignorable)
    {
        internal ushort Id = id;
        internal int Scalar = scalar, Cluster = cluster;
        internal bool Mark = mark, Ignorable = ignorable;
        internal JoiningForm Form;
        internal IndicRole IndicRole;
        internal int LigatureId, Component, ComponentCount, Advance, XOffset, YOffset;
        internal int MarkParent = -1;
        internal Glyph CopyWithId(ushort replacement) => new(replacement, Scalar, Cluster, Mark, Ignorable)
        {
            Form = Form, IndicRole = IndicRole, LigatureId = LigatureId, Component = Component, ComponentCount = ComponentCount
        };
    }

    internal static bool TryShape(ManagedOpenTypeFace face, string paragraph, int start, int length,
        OpenTypeShapingScript script, bool rightToLeft, [NotNullWhen(true)] out OpenTypeShapedGlyph[]? result,
        CancellationToken token = default)
    {
        result = null;
        token.ThrowIfCancellationRequested();
        if (length is < 1 or > MaximumRunLength || start < 0 || length > paragraph.Length || start > paragraph.Length - length ||
            face.IsVariable) return false;
        try
        {
            var shaper = new ManagedOpenTypeShaper(face, rightToLeft, token);
            result = shaper.Shape(paragraph, start, start + length, script);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException) { return false; }
    }

    private OpenTypeShapedGlyph[] Shape(string paragraph, int start, int end, OpenTypeShapingScript script)
    {
        if (script == OpenTypeShapingScript.Common)
            script = ResolveCommonScript(paragraph.AsSpan(start, end - start));
        if (script is OpenTypeShapingScript.Devanagari or OpenTypeShapingScript.Bengali or
            OpenTypeShapingScript.Gurmukhi or OpenTypeShapingScript.Gujarati or OpenTypeShapingScript.Tamil)
            return ShapeIndic(paragraph, start, end, script);
        ReadGlyphs(paragraph, start, end, script);
        uint scriptTag = script switch
        {
            OpenTypeShapingScript.Arabic => Tag("arab"u8),
            OpenTypeShapingScript.Hebrew => Tag("hebr"u8),
            OpenTypeShapingScript.Latin => Tag("latn"u8),
            OpenTypeShapingScript.Thai => Tag("thai"u8),
            OpenTypeShapingScript.Lao => Tag("lao "u8),
            _ => Tag("DFLT"u8)
        };
        var substitution = new OpenTypeGlyphLayout(face.GetTable(Tag("GSUB"u8)), scriptTag, positioning: false);
        var positioning = new OpenTypeGlyphLayout(face.GetTable(Tag("GPOS"u8)), scriptTag, positioning: true);
        if (script == OpenTypeShapingScript.Arabic)
        {
            AssignJoiningForms(paragraph, start, end);
            if (substitution.HasFeature(Tag("stch"u8)) ||
                _glyphs.Any(glyph => glyph.Form != JoiningForm.None) &&
                (!substitution.HasFeature(Tag("init"u8)) || !substitution.HasFeature(Tag("fina"u8))))
                throw OpenTypeLayoutData.Invalid();
            ApplyFeatures(substitution, [Tag("ccmp"u8), Tag("locl"u8), Tag("rtla"u8)], required: true);
            ApplyJoiningFeature("isol"u8, JoiningForm.Isolated);
            ApplyJoiningFeature("fina"u8, JoiningForm.Final);
            ApplyJoiningFeature("medi"u8, JoiningForm.Medial);
            ApplyJoiningFeature("init"u8, JoiningForm.Initial);
            ApplyFeatures(substitution, [Tag("rlig"u8)]);
            ApplyFeatures(substitution, [Tag("rclt"u8), Tag("calt"u8), Tag("clig"u8), Tag("liga"u8)]);
        }
        else
        {
            ApplyFeatures(substitution,
                [Tag("ccmp"u8), Tag("locl"u8), Tag("rlig"u8), Tag("rclt"u8), Tag("calt"u8), Tag("clig"u8), Tag("liga"u8),
                    rightToLeft ? Tag("rtla"u8) : Tag("ltra"u8)], required: true);
            if (!rightToLeft) ApplyFeatures(substitution, [Tag("ltrm"u8)]);
        }

        foreach (var glyph in _glyphs) glyph.Advance = face.GetAdvance(glyph.Id);
        if (_glyphs.Any(glyph => glyph.Mark) && !positioning.HasFeature(Tag("mark"u8)))
            throw OpenTypeLayoutData.Invalid();
        ApplyFeatures(positioning,
            [Tag("kern"u8), Tag("dist"u8), Tag("mark"u8), Tag("mkmk"u8), Tag("abvm"u8), Tag("blwm"u8), Tag("curs"u8)],
            required: true);
        if (!positioning.HasFeature(Tag("kern"u8))) ApplyLegacyKerning(new(face.GetTable(Tag("kern"u8))));
        return Finish();

        void ApplyJoiningFeature(ReadOnlySpan<byte> name, JoiningForm form)
        {
            uint feature = Tag(name);
            if (form != JoiningForm.Isolated && _glyphs.Any(glyph => glyph.Form == form) && !substitution.HasFeature(feature))
                throw OpenTypeLayoutData.Invalid();
            ApplyFeatures(substitution, [feature], form: form);
        }
    }

    private static OpenTypeShapingScript ResolveCommonScript(ReadOnlySpan<char> text)
    {
        foreach (Rune rune in text.EnumerateRunes())
            if (rune.Value is >= 0x0660 and <= 0x0669 or >= 0x06F0 and <= 0x06F9)
                return OpenTypeShapingScript.Arabic;
        return OpenTypeShapingScript.Common;
    }

    private void ReadGlyphs(string paragraph, int start, int end, OpenTypeShapingScript script)
    {
        int cluster = start;
        int saraAm = script switch { OpenTypeShapingScript.Thai => 0x0E33, OpenTypeShapingScript.Lao => 0x0EB3, _ => -1 };
        for (int offset = start; offset < end;)
        {
            Step();
            if (Rune.DecodeFromUtf16(paragraph.AsSpan(offset, end - offset), out var rune, out int length) != OperationStatus.Done)
                throw OpenTypeLayoutData.Invalid();
            int scalar = rune.Value;
            if (scalar == saraAm)
            {
                AddSaraAm(scalar, offset, ref cluster);
                offset += length;
                continue;
            }
            if (scalar is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF or 0x2044)
                throw OpenTypeLayoutData.Invalid(); // cmap variations and automatic fractions
            bool mark = Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark;
            bool ignorable = IsDefaultIgnorable(scalar);
            if (!rightToLeft && script is OpenTypeShapingScript.Arabic or OpenTypeShapingScript.Hebrew &&
                (mark || Rune.IsLetter(rune))) throw OpenTypeLayoutData.Invalid();
            if (!ignorable && mark && script is OpenTypeShapingScript.Latin or OpenTypeShapingScript.Common)
                throw OpenTypeLayoutData.Invalid();
            if (saraAm < 0 && mark && (_glyphs.Count == 0 || _glyphs[^1].Ignorable)) throw OpenTypeLayoutData.Invalid();
            if (!mark && scalar != 0x200D) cluster = offset;
            int mirrored = rightToLeft ? MirroredScalar(scalar) : scalar;
            ushort glyph = face.FindGlyph(mirrored);
            if (glyph == 0 && !ignorable || _glyphs.Count == MaximumRunLength) throw OpenTypeLayoutData.Invalid();
            _glyphs.Add(new(glyph, scalar, cluster, mark, ignorable));
            offset += length;
        }

        for (int startMark = 0; startMark < _glyphs.Count;)
        {
            if (!_glyphs[startMark].Mark)
            {
                startMark++;
                continue;
            }
            int endMark = startMark + 1;
            while (endMark < _glyphs.Count && _glyphs[endMark].Mark) endMark++;
            if (endMark > startMark + 1)
            {
                if (endMark - startMark > MaximumContext) throw OpenTypeLayoutData.Invalid();
                OrderCombiningMarks(startMark, endMark, script);
            }
            startMark = endMark;
        }
        if (script == OpenTypeShapingScript.Arabic) ComposeArabicLetters();
    }

    private void AddSaraAm(int scalar, int offset, ref int cluster)
    {
        // Sara Am expands to a nikhahit over the preceding base and a spacing vowel.
        // The nikhahit belongs below any preceding tone marks in the same cluster.
        int scriptStart = scalar & ~0x7F;
        int nikhahit = scriptStart + 0x4D, spacingVowel = scriptStart + 0x32;
        ushort markGlyph = face.FindGlyph(nikhahit), vowelGlyph = face.FindGlyph(spacingVowel);
        if (markGlyph == 0 || vowelGlyph == 0 || _glyphs.Count >= MaximumRunLength - 1)
            throw OpenTypeLayoutData.Invalid();
        if (_glyphs.Count == 0) cluster = offset;
        int at = _glyphs.Count;
        while (at > 0 && _glyphs[at - 1].Cluster == cluster &&
            _glyphs[at - 1].Scalar >= scriptStart + 0x48 && _glyphs[at - 1].Scalar <= scriptStart + 0x4B)
        {
            Step();
            at--;
        }
        _glyphs.Insert(at, new(markGlyph, nikhahit, cluster, mark: true, ignorable: false));
        _glyphs.Add(new(vowelGlyph, spacingVowel, cluster, mark: false, ignorable: false));
    }

    private void OrderCombiningMarks(int start, int end, OpenTypeShapingScript script)
    {
        for (int index = start + 1; index < end; index++)
        {
            var glyph = _glyphs[index];
            int rank = MarkOrder(glyph.Scalar, script);
            int target = index;
            while (rank != 0 && target > start && MarkOrder(_glyphs[target - 1].Scalar, script) > rank)
            {
                Step();
                _glyphs[target] = _glyphs[target - 1];
                target--;
            }
            _glyphs[target] = glyph;
        }
    }

    private static int MarkOrder(int scalar, OpenTypeShapingScript script) => script switch
    {
        // UAX #53 places shadda before the basic vowels. The other ranks
        // follow canonical combining classes for these Arabic signs.
        OpenTypeShapingScript.Arabic => scalar switch
        {
            0x0651 => 27,
            >= 0x064B and <= 0x0650 => scalar - 0x064B + 28,
            0x0652 => 34,
            0x0670 => 35,
            0x0655 => 220,
            0x0653 or 0x0654 => 230,
            _ => throw OpenTypeLayoutData.Invalid()
        },
        // Fixed-position marks use the typographic order of the Hebrew
        // OpenType consonant cluster, with consonant dots before vowels.
        OpenTypeShapingScript.Hebrew => scalar switch
        {
            0x05C1 => 10,
            0x05C2 => 11,
            0x05BC => 12,
            0x05BF => 13,
            0x05B9 or 0x05BA => 14,
            >= 0x05B1 and <= 0x05B3 => scalar - 0x05B1 + 15,
            >= 0x05B5 and <= 0x05B8 => scalar - 0x05B5 + 18,
            0x05C7 => 21,
            0x05B0 => 22,
            0x05B4 => 23,
            0x05BB => 24,
            0x05BD => 25,
            _ => throw OpenTypeLayoutData.Invalid()
        },
        OpenTypeShapingScript.Thai => scalar switch
        {
            0x0E3A => 9,
            0x0E38 or 0x0E39 => 103,
            >= 0x0E48 and <= 0x0E4B => 107,
            _ => 0
        },
        OpenTypeShapingScript.Lao => scalar switch
        {
            0x0EBA => 9,
            0x0EB8 or 0x0EB9 => 118,
            >= 0x0EC8 and <= 0x0ECB => 122,
            _ => 0
        },
        _ => throw OpenTypeLayoutData.Invalid()
    };

    private void ComposeArabicLetters()
    {
        for (int index = 0; index < _glyphs.Count;)
        {
            var starter = _glyphs[index++];
            if (starter.Mark) continue;
            int previousRank = 0;
            while (index < _glyphs.Count && _glyphs[index].Mark)
            {
                var mark = _glyphs[index];
                int composed = (starter.Scalar, mark.Scalar) switch
                {
                    (0x0627, 0x0653) => 0x0622,
                    (0x0627, 0x0654) => 0x0623,
                    (0x0648, 0x0654) => 0x0624,
                    (0x0627, 0x0655) => 0x0625,
                    (0x064A, 0x0654) => 0x0626,
                    (0x06D5, 0x0654) => 0x06C0,
                    (0x06C1, 0x0654) => 0x06C2,
                    (0x06D2, 0x0654) => 0x06D3,
                    _ => 0
                };
                if (composed != 0 && face.FindGlyph(composed) is > 0 and var replacement &&
                    previousRank < MarkOrder(mark.Scalar, OpenTypeShapingScript.Arabic))
                {
                    starter.Scalar = composed;
                    starter.Id = replacement;
                    Step(_glyphs.Count - index);
                    _glyphs.RemoveAt(index);
                }
                else
                {
                    if (composed != 0 || index + 1 < _glyphs.Count && _glyphs[index + 1].Mark)
                        previousRank = MarkOrder(mark.Scalar, OpenTypeShapingScript.Arabic);
                    index++;
                }
            }
        }
    }

    private void AssignJoiningForms(string paragraph, int start, int end)
    {
        JoiningClass previous = ContextJoining(paragraph.AsSpan(0, start), backwards: true);
        int following = 1;
        for (int index = 0; index < _glyphs.Count; index++)
        {
            Step();
            var glyph = _glyphs[index];
            var current = JoiningType(glyph.Scalar);
            if (current == JoiningClass.Transparent) continue;
            following = Math.Max(following, index + 1);
            while (following < _glyphs.Count && JoiningType(_glyphs[following].Scalar) == JoiningClass.Transparent) following++;
            var next = following < _glyphs.Count ? JoiningType(_glyphs[following].Scalar) :
                ContextJoining(paragraph.AsSpan(end), backwards: false);
            if (current is JoiningClass.Right or JoiningClass.Left or JoiningClass.Dual)
            {
                bool joinsPrevious = JoinsNext(previous) && JoinsPrevious(current);
                bool joinsNext = JoinsNext(current) && JoinsPrevious(next);
                glyph.Form = (joinsPrevious, joinsNext) switch
                {
                    (true, true) => JoiningForm.Medial,
                    (true, false) => JoiningForm.Final,
                    (false, true) => JoiningForm.Initial,
                    _ => JoiningForm.Isolated
                };
            }
            previous = current;
        }
    }

    private JoiningClass ContextJoining(ReadOnlySpan<char> context, bool backwards)
    {
        while (!context.IsEmpty)
        {
            Step();
            OperationStatus status = backwards ? Rune.DecodeLastFromUtf16(context, out var rune, out int length) :
                Rune.DecodeFromUtf16(context, out rune, out length);
            if (status != OperationStatus.Done) return JoiningClass.NonJoining;
            var type = JoiningType(rune.Value);
            if (type != JoiningClass.Transparent) return type;
            context = backwards ? context[..^length] : context[length..];
        }
        return JoiningClass.NonJoining;
    }

    private static bool JoinsNext(JoiningClass type) => type is JoiningClass.Left or JoiningClass.Dual or JoiningClass.Causing;
    private static bool JoinsPrevious(JoiningClass type) => type is JoiningClass.Right or JoiningClass.Dual or JoiningClass.Causing;

    private OpenTypeShapedGlyph[] Finish(bool zeroMarkAdvances = true)
    {
        int space = -1;
        var origins = new int[_glyphs.Count + 1];
        for (int index = 0; index < _glyphs.Count; index++)
        {
            var glyph = _glyphs[index];
            if (glyph.Ignorable)
            {
                if (space < 0) space = face.FindGlyph(' ');
                if (space == 0) throw OpenTypeLayoutData.Invalid();
                glyph.Id = (ushort)space;
                glyph.Advance = glyph.XOffset = glyph.YOffset = 0;
                glyph.MarkParent = -1;
            }
            else if (zeroMarkAdvances && _definition.Class(glyph) == 3) glyph.Advance = 0;
            if (glyph.Advance < 0) throw OpenTypeLayoutData.Invalid();
            origins[index + 1] = checked(origins[index] + glyph.Advance);
        }
        var shaped = new OpenTypeShapedGlyph[_glyphs.Count];
        for (int index = 0; index < _glyphs.Count; index++)
        {
            var glyph = _glyphs[index];
            if (glyph.MarkParent is >= 0 and var parent)
            {
                var basis = _glyphs[parent];
                int delta = rightToLeft ? origins[index + 1] - origins[parent + 1] : origins[parent] - origins[index];
                glyph.XOffset = checked(glyph.XOffset + basis.XOffset + delta);
                glyph.YOffset = checked(glyph.YOffset + basis.YOffset);
            }
            if (Math.Abs((long)glyph.XOffset) > face.UnitsPerEm * 64L || Math.Abs((long)glyph.YOffset) > face.UnitsPerEm * 64L)
                throw OpenTypeLayoutData.Invalid();
            int visual = rightToLeft ? shaped.Length - index - 1 : index;
            shaped[visual] = new(glyph.Id, glyph.Cluster, glyph.Advance, glyph.XOffset, glyph.YOffset);
        }
        return shaped;
    }

    private void ApplyFeatures(OpenTypeGlyphLayout layout, ReadOnlySpan<uint> features, bool required = false,
        JoiningForm form = JoiningForm.None, IndicRole roles = IndicRole.None)
    {
        foreach (int lookup in layout.Lookups(features, required))
        {
            for (int index = 0; index < _glyphs.Count;)
            {
                Step();
                if ((form == JoiningForm.None || _glyphs[index].Form == form) &&
                    (roles == IndicRole.None || (_glyphs[index].IndicRole & roles) != 0) &&
                    ApplyLookup(layout, lookup, index, 0, out int next)) index = next;
                else index++;
            }
        }
    }

    private void Step(int cost = 1)
    {
        _steps += cost;
        if (_steps > MaximumLayoutSteps) throw OpenTypeLayoutData.Invalid();
        if ((_steps & 1023) < cost) token.ThrowIfCancellationRequested();
    }

    private static uint Tag(ReadOnlySpan<byte> ascii) => BinaryPrimitives.ReadUInt32BigEndian(ascii);

    private sealed class GlyphDefinition
    {
        private readonly OpenTypeLayoutData _data;
        private readonly int _classes = -1, _markClasses = -1, _markSets = -1;

        internal GlyphDefinition(ReadOnlyMemory<byte> bytes)
        {
            _data = new(bytes);
            if (_data.IsEmpty) return;
            int minor = _data.Word(2);
            if (_data.Word(0) != 1 || minor > 3) throw OpenTypeLayoutData.Invalid();
            _classes = _data.Offset(0, 4, optional: true);
            _markClasses = _data.Offset(0, 10, optional: true);
            if (minor >= 2) _markSets = _data.Offset(0, 12, optional: true);
        }

        internal int Class(Glyph glyph) => _classes >= 0 ? _data.GlyphClass(_classes, glyph.Id) :
            glyph.Mark ? 3 : glyph.ComponentCount > 1 ? 2 : 1;

        internal bool Skip(Glyph glyph, int flags, int markSet)
        {
            int type = Class(glyph);
            if (type is 1 or 2 or 3 && (flags & (1 << type)) != 0) return true;
            if (type != 3) return false;
            if ((flags & 0x0010) != 0)
            {
                if (_markSets < 0 || _data.Word(_markSets) != 1 || markSet >= _data.Word(_markSets + 2))
                    throw OpenTypeLayoutData.Invalid();
                int coverage = _data.LongOffset(_markSets, _markSets + 4 + 4 * markSet);
                return _data.Coverage(coverage, glyph.Id) < 0;
            }
            int attachment = flags >> 8;
            return attachment != 0 && attachment != _data.GlyphClass(_markClasses, glyph.Id);
        }
    }
}
