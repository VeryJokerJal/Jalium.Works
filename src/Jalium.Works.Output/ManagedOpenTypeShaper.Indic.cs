using System.Buffers;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeShaper
{
    private const int DevanagariRa = 0x0930, DevanagariRra = 0x0931, DevanagariNukta = 0x093C, DevanagariVirama = 0x094D;
    private const int BengaliRa = 0x09B0, AssameseRa = 0x09F0, BengaliNukta = 0x09BC, BengaliVirama = 0x09CD;
    private const int NonJoiner = 0x200C, Joiner = 0x200D;
    private bool _limitToIndicSyllable;

    [Flags]
    private enum IndicRole : byte
    {
        None = 0, Reph = 1, BeforeBase = 2, Base = 4, AfterBase = 8, ExplicitHalf = 16, PreBaseForm = 32, InitialMatra = 64
    }

    private OpenTypeShapedGlyph[] ShapeIndic(string paragraph, int start, int end, OpenTypeShapingScript script)
    {
        if (rightToLeft) throw OpenTypeLayoutData.Invalid();
        var profile = IndicProfile.For(script);
        uint modern = profile.Modern, legacy = profile.Legacy;
        bool usePreBaseForms = script != OpenTypeShapingScript.Devanagari;
        var substitution = new OpenTypeGlyphLayout(face.GetTable(Tag("GSUB"u8)), modern, positioning: false, alternateScript: legacy);
        if (substitution.Script != modern && substitution.Script != legacy || !usePreBaseForms && substitution.HasFeature(Tag("pref"u8)))
            throw OpenTypeLayoutData.Invalid();
        var positioning = new OpenTypeGlyphLayout(face.GetTable(Tag("GPOS"u8)), modern, positioning: true, alternateScript: legacy);
        ReadIndicGlyphs(paragraph, start, end, profile);
        GroupIndicSyllables(profile);
        ApplyFeatures(substitution, [Tag("locl"u8), Tag("ccmp"u8)], required: true);

        bool legacyOrder = substitution.Script == legacy;
        PrepareIndicSyllables(substitution, legacyOrder, profile);
        _limitToIndicSyllable = true;
        ApplyFeatures(substitution, [Tag("nukt"u8)]);
        ApplyFeatures(substitution, [Tag("akhn"u8)]);
        ApplyFeatures(substitution, [Tag("rphf"u8)], roles: IndicRole.Reph);
        ApplyFeatures(substitution, [Tag("rkrf"u8)]);
        if (usePreBaseForms) ApplyFeatures(substitution, [Tag("pref"u8)], roles: IndicRole.PreBaseForm);
        ApplyFeatures(substitution, [Tag("blwf"u8)], roles: legacyOrder ? IndicRole.AfterBase : IndicRole.BeforeBase | IndicRole.AfterBase);
        ApplyFeatures(substitution, [Tag("half"u8)], roles: IndicRole.BeforeBase | IndicRole.ExplicitHalf);
        ApplyFeatures(substitution, [Tag("pstf"u8)], roles: IndicRole.AfterBase);
        ApplyFeatures(substitution, [Tag("vatu"u8)]);
        ApplyFeatures(substitution, [Tag("cjct"u8)]);
        _limitToIndicSyllable = false;

        FinishIndicReordering(paragraph, profile);
        if (profile.IsBengali) ApplyFeatures(substitution, [Tag("init"u8)], roles: IndicRole.InitialMatra);
        ApplyFeatures(substitution, [Tag("pres"u8), Tag("abvs"u8), Tag("blws"u8), Tag("psts"u8), Tag("haln"u8),
            Tag("calt"u8), Tag("clig"u8), Tag("liga"u8)]);
        foreach (var glyph in _glyphs) glyph.Advance = face.GetAdvance(glyph.Id);
        ApplyFeatures(positioning, [Tag("kern"u8), Tag("dist"u8), Tag("abvm"u8), Tag("blwm"u8), Tag("mark"u8),
            Tag("mkmk"u8)], required: true);
        if (!positioning.HasFeature(Tag("kern"u8))) ApplyLegacyKerning(new(face.GetTable(Tag("kern"u8))));
        return Finish(zeroMarkAdvances: false);
    }

    private void ReadIndicGlyphs(string paragraph, int start, int end, IndicProfile profile)
    {
        for (int offset = start; offset < end;)
        {
            Step();
            if (Rune.DecodeFromUtf16(paragraph.AsSpan(offset, end - offset), out var rune, out int length) != OperationStatus.Done)
                throw OpenTypeLayoutData.Invalid();
            int scalar = rune.Value;
            bool joinControl = scalar is Joiner or NonJoiner;
            if (!joinControl && IsDefaultIgnorable(scalar) || scalar is 0x2044)
                throw OpenTypeLayoutData.Invalid();
            if (profile.Script == OpenTypeShapingScript.Devanagari && offset + length < end && paragraph[offset + length] == DevanagariNukta)
            {
                int composed = scalar switch { 0x0928 => 0x0929, DevanagariRa => DevanagariRra, 0x0933 => 0x0934, _ => 0 };
                if (composed != 0 && face.FindGlyph(composed) != 0)
                {
                    scalar = composed;
                    length++;
                }
            }
            if (SplitIndicMatra(scalar) is { } split)
            {
                Add(split.Left, offset, true);
                Add(split.Right, offset, true);
                offset += length;
                continue;
            }
            int decomposed = scalar switch
            {
                0x0929 => 0x0928, 0x0931 => 0x0930, 0x0934 => 0x0933,
                0x0958 => 0x0915, 0x0959 => 0x0916, 0x095A => 0x0917, 0x095B => 0x091C,
                0x095C => 0x0921, 0x095D => 0x0922, 0x095E => 0x092B, 0x095F => 0x092F,
                0x09DC => 0x09A1, 0x09DD => 0x09A2, 0x09DF => 0x09AF,
                0x0A33 => 0x0A32, 0x0A36 => 0x0A38, 0x0A59 => 0x0A16, 0x0A5A => 0x0A17,
                0x0A5B => 0x0A1C, 0x0A5E => 0x0A2B,
                _ => 0
            };
            int nukta = profile.Nukta;
            if (decomposed != 0 && (scalar >= 0x0958 || face.FindGlyph(scalar) == 0) &&
                face.FindGlyph(decomposed) != 0 && face.FindGlyph(nukta) != 0)
            {
                Add(decomposed, offset, false);
                Add(nukta, offset, true);
            }
            else
            {
                bool mark = Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                    or UnicodeCategory.EnclosingMark;
                if (mark && !profile.IsModifier(scalar)) throw OpenTypeLayoutData.Invalid();
                Add(scalar, offset, mark, joinControl);
            }
            offset += length;
        }

        void Add(int scalar, int cluster, bool mark, bool ignorable = false)
        {
            ushort id = face.FindGlyph(scalar);
            if (id == 0 && !ignorable || _glyphs.Count == MaximumRunLength)
                throw OpenTypeLayoutData.Invalid();
            _glyphs.Add(new(id, scalar, cluster, mark, ignorable));
        }
    }

    private void GroupIndicSyllables(IndicProfile profile)
    {
        int nukta = profile.Nukta, virama = profile.Virama;
        for (int start = 0; start < _glyphs.Count;)
        {
            Step();
            var first = _glyphs[start];
            if (first.Ignorable) throw OpenTypeLayoutData.Invalid();
            bool consonant = profile.IsConsonant(first.Scalar);
            bool independentVowel = profile.IsVowel(first.Scalar);
            if (!consonant && !independentVowel && !profile.IsModifier(first.Scalar) &&
                first.Scalar is not (0x25CC or 0x00A0))
            {
                start++;
                continue;
            }
            if (profile.IsModifier(first.Scalar))
            {
                if (face.FindGlyph(0x25CC) is not (> 0 and var dottedCircle) || _glyphs.Count == MaximumRunLength)
                    throw OpenTypeLayoutData.Invalid();
                Step(_glyphs.Count - start);
                _glyphs.Insert(start, new(dottedCircle, 0x25CC, first.Cluster, mark: false, ignorable: false));
            }
            int end = start + 1;
            if (consonant || profile.AllowsVowelConjuncts && (independentVowel || first.Scalar is 0x25CC or 0x00A0))
            {
                if (At(end, nukta)) end++;
                while (At(end, virama) || profile.IsBengali && (At(end, Joiner) || At(end, NonJoiner)) && At(end + 1, virama))
                {
                    if (!At(end, virama)) end++;
                    end++;
                    if (At(end, Joiner) || At(end, NonJoiner))
                    {
                        end++;
                        break;
                    }
                    if (end == _glyphs.Count || !profile.IsConsonant(_glyphs[end].Scalar)) break;
                    end++;
                    if (At(end, nukta)) end++;
                }
            }
            while (end < _glyphs.Count && profile.IsModifier(_glyphs[end].Scalar)) end++;
            if (end - start > MaximumContext) throw OpenTypeLayoutData.Invalid();
            int clusterEnd = profile.IsBengali && _glyphs[end - 1].Scalar == NonJoiner ? end - 1 : end;
            for (int item = start; item < clusterEnd; item++) _glyphs[item].Cluster = first.Cluster;
            start = end;
        }

        bool At(int index, int scalar) => index < _glyphs.Count && _glyphs[index].Scalar == scalar;
    }

    private void PrepareIndicSyllables(OpenTypeGlyphLayout substitution, bool legacy, IndicProfile profile)
    {
        var probe = new ManagedOpenTypeShaper(face, false, token);
        var forms = new Dictionary<(uint Feature, ushort First, ushort Second, ushort? Joiner), bool>();
        int virama = profile.Virama, nukta = profile.Nukta;
        ushort halant = face.FindGlyph(virama);
        uint rephFeature = Tag("rphf"u8), belowFeature = Tag("blwf"u8), postFeature = Tag("pstf"u8);
        uint preFeature = Tag("pref"u8), halfFeature = Tag("half"u8);
        for (int start = 0; start < _glyphs.Count;)
        {
            int end = EndOfSyllable(start);
            int starter = _glyphs[start].Scalar;
            bool ra = starter == profile.Ra || profile.IsBengali && starter == AssameseRa;
            bool reph = end - start > 2 && ra && _glyphs[start + 1].Scalar == virama &&
                profile.IsConsonant(_glyphs[start + 2].Scalar) &&
                HasForm(rephFeature, _glyphs[start].Id, _glyphs[start + 1].Id);
            int first = start + (reph ? 2 : 0);
            int basis = first, lastConsonant = -1, preBaseForm = -1;
            bool vowelBase = profile.AllowsVowelConjuncts && (profile.IsVowel(_glyphs[first].Scalar) || _glyphs[first].Scalar is 0x25CC or 0x00A0);
            for (int index = end - 1; !vowelBase && index >= first; index--)
            {
                var glyph = _glyphs[index];
                if (!profile.IsConsonant(glyph.Scalar)) continue;
                if (lastConsonant < 0) lastConsonant = index;
                if (profile.Script != OpenTypeShapingScript.Devanagari && index > first && _glyphs[index - 1].Scalar == virama && HasForm(preFeature, halant, glyph.Id))
                {
                    preBaseForm = index - 1;
                    continue;
                }
                basis = index;
                ushort left = legacy ? glyph.Id : halant;
                ushort right = legacy ? halant : glyph.Id;
                if (!HasForm(belowFeature, left, right) && !HasForm(postFeature, left, right)) break;
            }
            for (int index = first; index < end; index++)
                _glyphs[index].IndicRole = index == basis ? IndicRole.Base : index < basis ? IndicRole.BeforeBase : IndicRole.AfterBase;
            if (reph) _glyphs[start].IndicRole = IndicRole.Reph;
            if (preBaseForm >= 0) _glyphs[preBaseForm].IndicRole |= IndicRole.PreBaseForm;
            if (_glyphs[end - 1].Scalar == Joiner)
            {
                var baseGlyph = _glyphs[basis];
                baseGlyph.IndicRole |= IndicRole.ExplicitHalf;
                // A font can implement the original RA + virama + ZWJ spelling through the RRA half form.
                if (profile.Script == OpenTypeShapingScript.Devanagari && end == basis + 3 && baseGlyph.Scalar == DevanagariRa && _glyphs[basis + 1].Scalar == virama &&
                    !HasForm(halfFeature, baseGlyph.Id, halant, _glyphs[end - 1].Id) &&
                    face.FindGlyph(DevanagariRra) is > 0 and var rra && HasForm(halfFeature, rra, halant, _glyphs[end - 1].Id))
                    baseGlyph.Id = rra;
            }
            if (legacy && lastConsonant > basis)
            {
                // Legacy Indic fonts match below-base forms in consonant–virama order.
                int after = lastConsonant + 1;
                if (after < end && _glyphs[after].Scalar == nukta) after++;
                int halantIndex = FindWithin(basis + 1, lastConsonant, glyph => glyph.Scalar == virama);
                if (halantIndex >= 0) MoveGlyph(halantIndex, after);
            }

            int matra = FindWithin(first, end, glyph => profile.IsPreBaseMatra(glyph.Scalar));
            if (matra >= 0)
            {
                if (FindWithin(matra + 1, end, glyph => profile.IsPreBaseMatra(glyph.Scalar)) >= 0)
                    throw OpenTypeLayoutData.Invalid();
                MoveGlyph(matra, first);
            }
            start = end;
        }

        bool HasForm(uint feature, ushort first, ushort second, ushort? joiner = null)
        {
            if (first == 0 || second == 0 || !substitution.HasFeature(feature)) return false;
            var key = (feature, first, second, joiner);
            if (forms.TryGetValue(key, out bool matched)) return matched;
            probe._glyphs.Clear();
            probe._glyphs.Add(new(first, 0, 0, mark: false, ignorable: false));
            probe._glyphs.Add(new(second, 0, 0, mark: false, ignorable: false));
            if (joiner is ushort control) probe._glyphs.Add(new(control, Joiner, 0, mark: false, ignorable: true));
            int initial = probe._glyphs.Count;
            probe.ApplyFeatures(substitution, [feature]);
            matched = probe._glyphs.Count < initial;
            forms.Add(key, matched);
            return matched;
        }
    }

    private void FinishIndicReordering(string paragraph, IndicProfile profile)
    {
        ushort halant = face.FindGlyph(profile.Virama);
        for (int start = 0; start < _glyphs.Count;)
        {
            int end = EndOfSyllable(start);
            int basis = FindWithin(start, end, static glyph => (glyph.IndicRole & IndicRole.Base) != 0);
            if (basis < 0) throw OpenTypeLayoutData.Invalid();
            int matra = FindWithin(start, basis, glyph => profile.IsPreBaseMatra(glyph.Scalar));
            if (matra >= 0 && profile.Script != OpenTypeShapingScript.Tamil)
                for (int index = basis - 1; index > matra; index--)
                    if (_glyphs[index].Id == halant)
                    {
                        int after = index + 1;
                        if (profile.IsBengali && after < basis && _glyphs[after].Ignorable) after++;
                        MoveGlyph(matra, after);
                        break;
                    }
            if (_glyphs[start] is { IndicRole: IndicRole.Reph } reph && reph.Id != face.FindGlyph(reph.Scalar))
            {
                int target = profile.IsBengali ? -1 : FindWithin(start + 1, basis, glyph => glyph.Id == halant);
                if (target >= 0) target++;
                else
                {
                    target = end;
                    while (target > basis + 1 && profile.IsAfterReph(_glyphs[target - 1].Scalar)) target--;
                }
                MoveGlyph(start, target);
            }
            if (profile.Script != OpenTypeShapingScript.Devanagari)
            {
                int pref = FindWithin(start, end, glyph => (glyph.IndicRole & IndicRole.PreBaseForm) != 0 && glyph.Id != halant);
                if (pref >= 0)
                {
                    basis = FindWithin(start, end, static glyph => (glyph.IndicRole & IndicRole.Base) != 0);
                    if (basis < 0) throw OpenTypeLayoutData.Invalid();
                    MoveGlyph(pref, basis);
                }
                if (profile.IsBengali && profile.IsPreBaseMatra(_glyphs[start].Scalar) && BeginsIndicWord(paragraph, _glyphs[start].Cluster))
                    _glyphs[start].IndicRole |= IndicRole.InitialMatra;
            }
            start = end;
        }
    }

    private static bool BeginsIndicWord(string paragraph, int offset)
    {
        if (offset == 0) return true;
        if (Rune.DecodeLastFromUtf16(paragraph.AsSpan(0, offset), out var previous, out _) != OperationStatus.Done) return false;
        return !Rune.IsLetterOrDigit(previous) && Rune.GetUnicodeCategory(previous) is not
            (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format);
    }

    private int EndOfSyllable(int start)
    {
        int end = start + 1;
        while (end < _glyphs.Count && _glyphs[end].Cluster == _glyphs[start].Cluster) end++;
        Step(end - start);
        return end;
    }

    private int FindWithin(int start, int end, Predicate<Glyph> match) => _glyphs.FindIndex(start, end - start, match);

    private void MoveGlyph(int index, int before)
    {
        int target = before > index ? before - 1 : before;
        if (target == index) return;
        var glyph = _glyphs[index];
        Step(Math.Abs(target - index));
        int direction = target > index ? 1 : -1;
        for (int at = index; at != target; at += direction) _glyphs[at] = _glyphs[at + direction];
        _glyphs[target] = glyph;
    }

    private static bool IsDevanagariConsonant(int scalar) => scalar is >= 0x0915 and <= 0x0939 or >= 0x0958 and <= 0x095F
        or >= 0x0978 and <= 0x097F;

    private static bool IsDevanagariVowel(int scalar) => scalar is >= 0x0904 and <= 0x0914 or 0x0960 or 0x0961
        or >= 0x0972 and <= 0x0977;

    private static bool IsDevanagariModifier(int scalar) => scalar is 0x093A or 0x093B or DevanagariNukta or >= 0x093E and <= 0x094F
        or >= 0x0955 and <= 0x0957 or 0x0962 or 0x0963 || IsDevanagariSyllableMark(scalar);

    private static bool IsDevanagariSyllableMark(int scalar) => scalar is >= 0x0900 and <= 0x0903 or 0x0951 or 0x0952
        or >= 0x1CD0 and <= 0x1CD2 or >= 0x1CD4 and <= 0x1CE8 or >= 0xA8E0 and <= 0xA8F1;
}
