using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>Native DrawingML numbering schemes for an automatically numbered slide paragraph.</summary>
public enum SlideNumberingScheme
{
    ArabicPeriod, ArabicPlain, ArabicClosingParenthesis, ArabicParentheses,
    LowerLetterPeriod, LowerLetterClosingParenthesis, LowerLetterParentheses,
    UpperLetterPeriod, UpperLetterClosingParenthesis, UpperLetterParentheses,
    LowerRomanPeriod, LowerRomanClosingParenthesis, LowerRomanParentheses,
    UpperRomanPeriod, UpperRomanClosingParenthesis, UpperRomanParentheses,
    Circled, CircledBlack, CircledWhite, FullWidthArabicPeriod, FullWidthArabicPlain,
    SimplifiedChinesePeriod, SimplifiedChinesePlain, TraditionalChinesePeriod, TraditionalChinesePlain,
    JapaneseDoubleBytePeriod, JapaneseKoreanPeriod, JapaneseKoreanPlain,
    ArabicAlphabetMinus, ArabicAbjadMinus, HebrewMinus,
    ThaiLetterPeriod, ThaiLetterClosingParenthesis, ThaiLetterParentheses,
    ThaiNumberPeriod, ThaiNumberClosingParenthesis, ThaiNumberParentheses,
    HindiLetterPeriod, HindiConsonantPeriod, HindiNumberPeriod, HindiNumberClosingParenthesis
}

internal static class SlideNumbering
{
    private enum Digits
    {
        Decimal, LowerLetter, UpperLetter, LowerRoman, UpperRoman, Circled, CircledBlack, CircledWhite,
        FullWidth, Chinese, TraditionalChinese, ArabicAlphabet, ArabicAbjad, Hebrew, ThaiLetter, ThaiNumber,
        HindiLetter, HindiConsonant, HindiNumber
    }

    private readonly record struct Scheme(string Token, Digits Digits, string Suffix = ".", string Prefix = "");

    private static readonly Scheme[] Schemes =
    [
        new("arabicPeriod", Digits.Decimal),
        new("arabicPlain", Digits.Decimal, ""),
        new("arabicParenR", Digits.Decimal, ")"),
        new("arabicParenBoth", Digits.Decimal, ")", "("),
        new("alphaLcPeriod", Digits.LowerLetter),
        new("alphaLcParenR", Digits.LowerLetter, ")"),
        new("alphaLcParenBoth", Digits.LowerLetter, ")", "("),
        new("alphaUcPeriod", Digits.UpperLetter),
        new("alphaUcParenR", Digits.UpperLetter, ")"),
        new("alphaUcParenBoth", Digits.UpperLetter, ")", "("),
        new("romanLcPeriod", Digits.LowerRoman),
        new("romanLcParenR", Digits.LowerRoman, ")"),
        new("romanLcParenBoth", Digits.LowerRoman, ")", "("),
        new("romanUcPeriod", Digits.UpperRoman),
        new("romanUcParenR", Digits.UpperRoman, ")"),
        new("romanUcParenBoth", Digits.UpperRoman, ")", "("),
        new("circleNumDbPlain", Digits.Circled, ""),
        new("circleNumWdBlackPlain", Digits.CircledBlack, ""),
        new("circleNumWdWhitePlain", Digits.CircledWhite, ""),
        new("arabicDbPeriod", Digits.FullWidth, "．"),
        new("arabicDbPlain", Digits.FullWidth, ""),
        new("ea1ChsPeriod", Digits.Chinese),
        new("ea1ChsPlain", Digits.Chinese, ""),
        new("ea1ChtPeriod", Digits.TraditionalChinese),
        new("ea1ChtPlain", Digits.TraditionalChinese, ""),
        new("ea1JpnChsDbPeriod", Digits.Chinese, "．"),
        new("ea1JpnKorPeriod", Digits.Chinese),
        new("ea1JpnKorPlain", Digits.Chinese, ""),
        new("arabic1Minus", Digits.ArabicAlphabet, "-"),
        new("arabic2Minus", Digits.ArabicAbjad, "-"),
        new("hebrew2Minus", Digits.Hebrew, "-"),
        new("thaiAlphaPeriod", Digits.ThaiLetter),
        new("thaiAlphaParenR", Digits.ThaiLetter, ")"),
        new("thaiAlphaParenBoth", Digits.ThaiLetter, ")", "("),
        new("thaiNumPeriod", Digits.ThaiNumber),
        new("thaiNumParenR", Digits.ThaiNumber, ")"),
        new("thaiNumParenBoth", Digits.ThaiNumber, ")", "("),
        new("hindiAlphaPeriod", Digits.HindiLetter),
        new("hindiAlpha1Period", Digits.HindiConsonant),
        new("hindiNumPeriod", Digits.HindiNumber),
        new("hindiNumParenR", Digits.HindiNumber, ")")
    ];

    private static readonly Dictionary<string, SlideNumberingScheme> Tokens = Schemes
        .Select((entry, index) => (entry.Token, Value: (SlideNumberingScheme)index))
        .ToDictionary(entry => entry.Token, entry => entry.Value, StringComparer.Ordinal);

    internal static bool TryFromDrawingMl(string? token, out SlideNumberingScheme scheme) =>
        Tokens.TryGetValue(token ?? "", out scheme);

    internal static string DrawingMl(SlideNumberingScheme scheme) => Schemes[(int)scheme].Token;

    internal static (string Format, string Prefix, string Suffix)? OpenDocument(SlideNumberingScheme scheme)
    {
        var entry = Schemes[(int)scheme];
        string? format = entry.Digits switch
        {
            Digits.Decimal => "1", Digits.LowerLetter => "a", Digits.UpperLetter => "A",
            Digits.LowerRoman => "i", Digits.UpperRoman => "I",
            _ => null
        };
        return format is null ? null : (format, entry.Prefix, entry.Suffix);
    }

    internal static SlideNumberingScheme? FromOpenDocument(string format, string prefix, string suffix)
    {
        for (int index = 0; index < Schemes.Length; index++)
        {
            var scheme = (SlideNumberingScheme)index;
            if (OpenDocument(scheme) == (format, prefix, suffix)) return scheme;
        }
        return null;
    }

    internal static string Format(int number, SlideNumberingScheme scheme)
    {
        var entry = Schemes[(int)scheme];
        string label = entry.Digits switch
        {
            Digits.LowerLetter => TextNumbering.Format(number, TextListFormat.LowerLetter),
            Digits.UpperLetter => TextNumbering.Format(number, TextListFormat.UpperLetter),
            Digits.LowerRoman => TextNumbering.Format(number, TextListFormat.LowerRoman),
            Digits.UpperRoman => TextNumbering.Format(number, TextListFormat.UpperRoman),
            Digits.Circled when number is >= 1 and <= 20 => char.ConvertFromUtf32(0x245F + number),
            Digits.Circled when number is >= 21 and <= 35 => char.ConvertFromUtf32(0x3251 + number - 21),
            Digits.Circled when number is >= 36 and <= 50 => char.ConvertFromUtf32(0x32B1 + number - 36),
            Digits.CircledBlack when number is >= 1 and <= 10 => char.ConvertFromUtf32(0x2775 + number),
            Digits.CircledBlack when number is >= 11 and <= 20 => char.ConvertFromUtf32(0x24EB + number - 11),
            Digits.CircledWhite when number is >= 1 and <= 10 => char.ConvertFromUtf32(0x277F + number),
            Digits.CircledWhite when number is >= 11 and <= 20 => char.ConvertFromUtf32(0x245F + number),
            Digits.FullWidth => SubstituteDigits(number, '０'),
            Digits.Chinese or Digits.TraditionalChinese => Chinese(number, entry.Digits == Digits.TraditionalChinese),
            Digits.ArabicAlphabet => Letters(number, "أبتثجحخدذرزسشصضطظعغفقكلمنهوي"),
            Digits.ArabicAbjad => Letters(number, "أبجدهوزحطيكلمنسعفصقرشتثخذضظغ"),
            Digits.Hebrew => Hebrew(number),
            Digits.ThaiLetter => Letters(number, "กขคฆงจฉชซฌญฎฏฐฑฒณดตถทธนบปผฝพฟภมยรลวศษสหฬอฮ"),
            Digits.ThaiNumber => SubstituteDigits(number, '๐'),
            Digits.HindiNumber => SubstituteDigits(number, '०'),
            Digits.HindiLetter => Letters(number, "अआइईउऊऋऌएऐओऔ"),
            Digits.HindiConsonant => Letters(number, "कखगघङचछजझञटठडढणतथदधनपफबभमयरलवशषसह"),
            _ => number.ToString(CultureInfo.InvariantCulture)
        };
        // The bidi marker reads right-to-left on its own, within a left-to-right paragraph.
        if (entry.Digits is Digits.ArabicAlphabet or Digits.ArabicAbjad or Digits.Hebrew)
            return "\u200F" + label + entry.Suffix + "\u200F";
        return entry.Prefix + label + entry.Suffix;
    }

    private static string SubstituteDigits(int number, char zero) =>
        new(number.ToString(CultureInfo.InvariantCulture).Select(ch => (char)(zero + ch - '0')).ToArray());

    private static string Letters(int number, string alphabet) => number is > 0 && number <= alphabet.Length * 30
        ? new(alphabet[(number - 1) % alphabet.Length], (number - 1) / alphabet.Length + 1)
        : number.ToString(CultureInfo.InvariantCulture);

    private static string Chinese(int number, bool traditional)
    {
        const string digits = "零一二三四五六七八九";
        if (number <= 0 || number > 99_999) return number.ToString(CultureInfo.InvariantCulture);
        if (number < 10) return digits[number].ToString();
        var label = new StringBuilder();
        string units = traditional ? " 十百千萬" : " 十百千万";
        bool zero = false;
        int power = 10_000;
        for (int position = 4; position >= 0; position--, power /= 10)
        {
            int value = number / power % 10;
            if (value == 0) { zero |= label.Length > 0; continue; }
            if (zero) { label.Append(digits[0]); zero = false; }
            if (value != 1 || position != 1 || label.Length > 0) label.Append(digits[value]);
            if (position != 0) label.Append(units[position]);
        }
        return label.ToString();
    }

    private static string Hebrew(int number)
    {
        if (number is < 1 or > 999) return number.ToString(CultureInfo.InvariantCulture);
        var label = new StringBuilder();
        int hundreds = number / 100;
        while (hundreds >= 4) { label.Append('ת'); hundreds -= 4; }
        if (hundreds > 0) label.Append("קרש"[hundreds - 1]);
        number %= 100;
        if (number is 15 or 16) return label.Append(number == 15 ? "טו" : "טז").ToString();
        if (number >= 10) label.Append("יכלמנסעפצ"[number / 10 - 1]);
        if (number % 10 != 0) label.Append("אבגדהוזחט"[number % 10 - 1]);
        return label.ToString();
    }
}

/// <summary>Tracks numbering independently at each of the nine DrawingML list levels.</summary>
internal sealed class SlideListCounter
{
    private readonly int[] _values = new int[9];
    private readonly SlideNumberingScheme[] _schemes = new SlideNumberingScheme[9];

    internal string? Marker(SlideRichParagraph paragraph)
    {
        var (number, _) = Next(paragraph);
        if (number != 0) return SlideNumbering.Format(number, paragraph.Numbering);
        if (paragraph.Bullet != SlideBulletKind.Character) return null;
        // Symbol font's private-use bullet has a portable Unicode equivalent.
        return paragraph.BulletCharacter == "\uF0B7" &&
            string.Equals(paragraph.BulletAppearance?.Font?.Family, "Symbol", StringComparison.OrdinalIgnoreCase)
                ? "•" : paragraph.BulletCharacter;
    }

    internal (int Value, bool NewSequence) Next(SlideRichParagraph paragraph, int? inheritedStart = null)
    {
        int level = paragraph.EffectiveListLevel;
        _values.AsSpan(level + 1).Clear();
        if (paragraph.Bullet != SlideBulletKind.ArabicPeriod)
        {
            _values[level] = 0;
            return (0, false);
        }

        var restart = paragraph.Placeholder is { } binding ? binding.Local?.Bullet?.StartAt : paragraph.StartAt;
        bool starts = _values[level] == 0 || _schemes[level] != paragraph.Numbering || restart.HasValue;
        int value = starts ? restart ?? inheritedStart ?? paragraph.StartAt ?? 1 : _values[level] + 1;
        _schemes[level] = paragraph.Numbering;
        _values[level] = value;
        return (value, starts);
    }
}
