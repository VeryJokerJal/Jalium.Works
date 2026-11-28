using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum TextThemeFontRole { MajorLatin, MinorLatin, MajorEastAsian, MinorEastAsian, MajorComplexScript, MinorComplexScript }

/// <summary>A theme slot and its optional fallback, or a directly specified font.</summary>
public sealed record TextFontReference(string? Family = null, TextThemeFontRole? ThemeRole = null)
{
    internal bool IsValid => (Family is not null || ThemeRole.HasValue) &&
        (Family is null || TextStyleResolver.ValidName(Family)) && (ThemeRole is null || Enum.IsDefined(ThemeRole.Value));
}

public sealed record TextScriptFonts(TextFontReference? Latin = null, TextFontReference? EastAsian = null,
    TextFontReference? ComplexScript = null, TextFontReference? HighAnsi = null)
{
    internal bool IsValid => Latin?.IsValid != false && EastAsian?.IsValid != false && ComplexScript?.IsValid != false &&
        HighAnsi?.IsValid != false;

    internal bool UsesTheme => Latin?.ThemeRole is not null || EastAsian?.ThemeRole is not null ||
        ComplexScript?.ThemeRole is not null || HighAnsi?.ThemeRole is not null;

    internal TextScriptFonts Overlay(TextScriptFonts? parent) =>
        parent is null ? this : new(Latin ?? parent.Latin, EastAsian ?? parent.EastAsian, ComplexScript ?? parent.ComplexScript,
            HighAnsi ?? (Latin is null ? parent.HighAnsi : null));
}

/// <summary>A Word theme color name and its native luminance adjustments.</summary>
public sealed record TextThemeColor(string Slot, byte? Tint = null, byte? Shade = null)
{
    internal bool IsValid => Slot is not null && TextTheme.ColorNames.ContainsKey(Slot);
}

public sealed record TextThemeFontFamily(string? Latin = null, string? EastAsian = null, string? ComplexScript = null)
{
    public ImmutableDictionary<string, string> SupplementalFonts { get; init; } = ImmutableDictionary<string, string>.Empty;

    internal bool IsValid => (Latin is null || TextStyleResolver.ValidName(Latin)) &&
        (EastAsian is null || TextStyleResolver.ValidName(EastAsian)) &&
        (ComplexScript is null || TextStyleResolver.ValidName(ComplexScript)) &&
        SupplementalFonts is { Count: <= 256 } && SupplementalFonts.All(pair =>
            pair.Key.Length == 4 && pair.Key.All(char.IsAsciiLetter) && TextStyleResolver.ValidName(pair.Value));
}

/// <summary>Colors, theme font families and the document settings used to resolve them.</summary>
public sealed record TextTheme(string Name, ImmutableDictionary<string, string> Colors,
    TextThemeFontFamily MajorFonts, TextThemeFontFamily MinorFonts)
{
    internal static readonly ImmutableDictionary<string, string> ColorNames = new Dictionary<string, string>
    {
        ["dark1"] = "dk1", ["light1"] = "lt1", ["dark2"] = "dk2", ["light2"] = "lt2",
        ["text1"] = "dk1", ["background1"] = "lt1", ["text2"] = "dk2", ["background2"] = "lt2",
        ["accent1"] = "accent1", ["accent2"] = "accent2", ["accent3"] = "accent3",
        ["accent4"] = "accent4", ["accent5"] = "accent5", ["accent6"] = "accent6",
        ["hyperlink"] = "hlink", ["followedHyperlink"] = "folHlink"
    }.ToImmutableDictionary(StringComparer.Ordinal);

    public ImmutableDictionary<string, string> ColorMapping { get; init; } = ImmutableDictionary<string, string>.Empty;
    public string? LatinLanguage { get; init; }
    public string? EastAsianLanguage { get; init; }
    public string? ComplexScriptLanguage { get; init; }

    public static TextTheme CreateDefault() => new("Jalium Works", SlideDesignProjection.DefaultColors,
        new("Aptos Display"), new("Aptos"));

    public string? ResolveColor(TextThemeColor reference)
    {
        if (!reference.IsValid) return null;
        string slot = ColorMapping.GetValueOrDefault(reference.Slot) ?? ColorNames[reference.Slot];
        if (!Colors.TryGetValue(slot, out var color)) return null;
        return reference.Tint is { } tint ? SlideThemeColors.AdjustLightness(color, tint / 255d, 1 - tint / 255d) :
            reference.Shade is { } shade ? SlideThemeColors.AdjustLightness(color, shade / 255d, 0) : color;
    }

    internal string? ResolveFont(TextThemeFontRole role)
    {
        bool major = role is TextThemeFontRole.MajorLatin or TextThemeFontRole.MajorEastAsian or TextThemeFontRole.MajorComplexScript;
        var family = major ? MajorFonts : MinorFonts;
        var (native, language) = role switch
        {
            TextThemeFontRole.MajorEastAsian or TextThemeFontRole.MinorEastAsian => (family.EastAsian, EastAsianLanguage),
            TextThemeFontRole.MajorComplexScript or TextThemeFontRole.MinorComplexScript => (family.ComplexScript, ComplexScriptLanguage),
            _ => (family.Latin, LatinLanguage)
        };
        return (ScriptForLanguage(language) is { } script ? family.SupplementalFonts.GetValueOrDefault(script) : null) ?? native;
    }

    internal bool IsValid => TextStyleResolver.ValidName(Name) &&
        Colors is not null && Colors.Count == SlideDesignProjection.ColorSlots.Length &&
        Colors.All(pair => SlideDesignProjection.ColorSlots.Contains(pair.Key) && TextStyleResolver.ValidColor(pair.Value)) &&
        MajorFonts?.IsValid == true && MinorFonts?.IsValid == true &&
        ColorMapping is not null && ColorMapping.All(pair => ColorNames.ContainsKey(pair.Key) &&
            pair.Key is not ("dark1" or "dark2" or "light1" or "light2") && SlideDesignProjection.ColorSlots.Contains(pair.Value)) &&
        ValidLanguage(LatinLanguage) && ValidLanguage(EastAsianLanguage) && ValidLanguage(ComplexScriptLanguage);

    private static bool ValidLanguage(string? language) => language is null || language is { Length: > 0 and <= 63 } &&
        language.All(character => character == '-' || char.IsAsciiLetterOrDigit(character));

    private static string? ScriptForLanguage(string? language)
    {
        if (language is null) return null;
        var parts = language.Split('-');
        if (parts.FirstOrDefault(part => part.Length == 4 && part.All(char.IsAsciiLetter)) is { } script)
            return char.ToUpperInvariant(script[0]) + script[1..].ToLowerInvariant();
        return parts[0].ToLowerInvariant() switch
        {
            "zh" => parts.Length > 1 && parts[1].ToUpperInvariant() is "TW" or "HK" or "MO" ? "Hant" : "Hans",
            "ja" => "Jpan", "ko" => "Hang", "ar" or "fa" or "ur" => "Arab", "he" => "Hebr",
            "hi" or "mr" or "ne" => "Deva", "bn" => "Beng", "gu" => "Gujr", "ta" => "Taml",
            "te" => "Telu", "th" => "Thai", "ka" => "Geor", "am" => "Ethi", _ => null
        };
    }
}

/// <summary>Sets the theme used by the existing document styles, as a single undoable change.</summary>
public sealed record SetTextTheme(TextTheme? Theme) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持文档主题。");
        if (Theme?.IsValid == false) throw new InvalidDataException("主题颜色、字体或映射无效。");
        if (text.Styles?.Theme == Theme) return text;
        return text with { Styles = (text.Styles ?? TextStyleResolver.BuiltIn) with { Theme = Theme } };
    }
}

internal static class TextScriptFontLayout
{
    internal static IEnumerable<(string Text, int Offset, string? Family)> Split(string text, TextFormat effective)
    {
        string? latin = effective.Font;
        string? eastAsian = effective.Fonts?.EastAsian?.Family ?? latin;
        string? complex = effective.Fonts?.ComplexScript?.Family ?? latin;
        string? highAnsi = effective.Fonts?.HighAnsi?.Family ?? latin;
        if (text.Length == 0 || eastAsian == latin && complex == latin && highAnsi == latin)
        {
            yield return (text, 0, latin);
            yield break;
        }

        int start = 0;
        string? family = null;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            int index = elements.ElementIndex;
            int scalar = Rune.TryGetRuneAt(text, index, out var rune) ? rune.Value : 0;
            string? next = scalar switch
            {
                >= 0x2E80 and <= 0xA4CF or >= 0xAC00 and <= 0xD7FF or >= 0xF900 and <= 0xFAFF or
                    >= 0xFF00 and <= 0xFFEF or >= 0x20000 and <= 0x323AF => eastAsian,
                >= 0x0590 and <= 0x08FF or >= 0x0900 and <= 0x109F or >= 0x1780 and <= 0x17FF or
                    >= 0xFB1D and <= 0xFDFF or >= 0xFE70 and <= 0xFEFF => complex,
                > 0x7F => highAnsi,
                _ => latin
            };
            if (index != 0 && family != next)
            {
                yield return (text[start..index], start, family);
                start = index;
            }
            family = next;
        }
        yield return (text[start..], start, family);
    }
}
