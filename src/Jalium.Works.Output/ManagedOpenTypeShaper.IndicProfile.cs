namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeShaper
{
    private static (int Left, int Right)? SplitIndicMatra(int scalar) => scalar switch
    {
        0x09CB => (0x09C7, 0x09BE), 0x09CC => (0x09C7, 0x09D7),
        0x0BCA => (0x0BC6, 0x0BBE), 0x0BCB => (0x0BC7, 0x0BBE), 0x0BCC => (0x0BC6, 0x0BD7),
        _ => null
    };

    private readonly record struct IndicProfile(OpenTypeShapingScript Script, uint Modern, uint Legacy, int Ra, int Nukta, int Virama)
    {
        internal static IndicProfile For(OpenTypeShapingScript script) => script switch
        {
            OpenTypeShapingScript.Devanagari => new(script, Tag("dev2"u8), Tag("deva"u8), DevanagariRa, DevanagariNukta, DevanagariVirama),
            OpenTypeShapingScript.Bengali => new(script, Tag("bng2"u8), Tag("beng"u8), BengaliRa, BengaliNukta, BengaliVirama),
            OpenTypeShapingScript.Gurmukhi => new(script, Tag("gur2"u8), Tag("guru"u8), 0x0A30, 0x0A3C, 0x0A4D),
            OpenTypeShapingScript.Gujarati => new(script, Tag("gjr2"u8), Tag("gujr"u8), 0x0AB0, 0x0ABC, 0x0ACD),
            OpenTypeShapingScript.Tamil => new(script, Tag("tml2"u8), Tag("taml"u8), 0x0BB0, -1, 0x0BCD),
            _ => throw OpenTypeLayoutData.Invalid()
        };

        internal bool IsBengali => Script == OpenTypeShapingScript.Bengali;
        internal bool AllowsVowelConjuncts => Script != OpenTypeShapingScript.Devanagari;

        internal bool IsConsonant(int scalar) => Script switch
        {
            OpenTypeShapingScript.Bengali => scalar is >= 0x0995 and <= 0x09A8 or >= 0x09AA and <= 0x09B0 or 0x09B2 or
                >= 0x09B6 and <= 0x09B9 or 0x09CE or 0x09DC or 0x09DD or 0x09DF or AssameseRa or 0x09F1,
            OpenTypeShapingScript.Gurmukhi => scalar is >= 0x0A15 and <= 0x0A28 or >= 0x0A2A and <= 0x0A30 or 0x0A32 or 0x0A33 or
                0x0A35 or 0x0A36 or 0x0A38 or 0x0A39 or >= 0x0A59 and <= 0x0A5C or 0x0A5E,
            OpenTypeShapingScript.Gujarati => scalar is >= 0x0A95 and <= 0x0AA8 or >= 0x0AAA and <= 0x0AB0 or 0x0AB2 or 0x0AB3 or
                >= 0x0AB5 and <= 0x0AB9 or 0x0AF9,
            OpenTypeShapingScript.Tamil => scalar is 0x0B95 or 0x0B99 or 0x0B9A or 0x0B9C or 0x0B9E or 0x0B9F or 0x0BA3 or 0x0BA4 or
                0x0BA8 or 0x0BA9 or 0x0BAA or >= 0x0BAE and <= 0x0BB9,
            _ => IsDevanagariConsonant(scalar)
        };

        internal bool IsVowel(int scalar) => Script switch
        {
            OpenTypeShapingScript.Bengali => scalar is >= 0x0985 and <= 0x098C or 0x098F or 0x0990 or 0x0993 or 0x0994 or 0x09E0 or 0x09E1,
            OpenTypeShapingScript.Gurmukhi => scalar is >= 0x0A05 and <= 0x0A0A or 0x0A0F or 0x0A10 or 0x0A13 or 0x0A14 or 0x0A72 or 0x0A73,
            OpenTypeShapingScript.Gujarati => scalar is >= 0x0A85 and <= 0x0A8D or 0x0A8F or 0x0A90 or 0x0A91 or 0x0A93 or 0x0A94 or 0x0AE0 or 0x0AE1,
            OpenTypeShapingScript.Tamil => scalar is >= 0x0B85 and <= 0x0B8A or >= 0x0B8E and <= 0x0B90 or >= 0x0B92 and <= 0x0B94,
            _ => IsDevanagariVowel(scalar)
        };

        internal bool IsModifier(int scalar) => Script switch
        {
            OpenTypeShapingScript.Bengali => scalar is >= 0x0981 and <= 0x0983 or BengaliNukta or >= 0x09BE and <= 0x09C4 or
                0x09C7 or 0x09C8 or >= 0x09CB and <= BengaliVirama or 0x09D7 or 0x09E2 or 0x09E3 or 0x09FE,
            OpenTypeShapingScript.Gurmukhi => scalar is >= 0x0A01 and <= 0x0A03 or 0x0A3C or >= 0x0A3E and <= 0x0A42 or 0x0A47 or 0x0A48 or
                >= 0x0A4B and <= 0x0A4D or 0x0A51 or 0x0A70 or 0x0A71 or 0x0A75,
            OpenTypeShapingScript.Gujarati => scalar is >= 0x0A81 and <= 0x0A83 or 0x0ABC or >= 0x0ABE and <= 0x0AC5 or 0x0AC7 or 0x0AC8 or
                0x0AC9 or >= 0x0ACB and <= 0x0ACD or 0x0AE2 or 0x0AE3 or >= 0x0AFA and <= 0x0AFF,
            OpenTypeShapingScript.Tamil => scalar is 0x0B82 or >= 0x0BBE and <= 0x0BC2 or >= 0x0BC6 and <= 0x0BC8 or
                >= 0x0BCA and <= 0x0BCD or 0x0BD7,
            _ => IsDevanagariModifier(scalar)
        };

        internal bool IsPreBaseMatra(int scalar) => Script switch
        {
            OpenTypeShapingScript.Bengali => scalar is 0x09BF or 0x09C7 or 0x09C8,
            OpenTypeShapingScript.Gurmukhi => scalar == 0x0A3F,
            OpenTypeShapingScript.Gujarati => scalar == 0x0ABF,
            OpenTypeShapingScript.Tamil => scalar is >= 0x0BC6 and <= 0x0BC8,
            _ => scalar == 0x093F
        };

        internal bool IsAfterReph(int scalar) => Script switch
        {
            OpenTypeShapingScript.Bengali => scalar is 0x09BE or 0x09C0 or 0x09D7 or >= 0x0981 and <= 0x0983 or 0x09FE,
            OpenTypeShapingScript.Gurmukhi => IsModifier(scalar),
            OpenTypeShapingScript.Gujarati => scalar is >= 0x0A81 and <= 0x0A83 or 0x0ABE or 0x0AC0 or >= 0x0AC1 and <= 0x0AC4 or 0x0AC9 or
                0x0ACB or 0x0ACC or 0x0AE2 or 0x0AE3,
            OpenTypeShapingScript.Tamil => scalar == 0x0B82,
            _ => IsDevanagariSyllableMark(scalar)
        };
    }
}
