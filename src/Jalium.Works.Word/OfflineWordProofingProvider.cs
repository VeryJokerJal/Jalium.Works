using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

/// <summary>A small in-process fallback for common spelling and repetition rules.</summary>
public sealed class OfflineWordProofingProvider : IWordProofingProvider
{
    public static OfflineWordProofingProvider Instance { get; } = new();

    private sealed record LanguageRules(Dictionary<string, string> Corrections, Dictionary<string, ImmutableArray<string>> Synonyms);

    private static readonly Dictionary<string, LanguageRules> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = new(new(StringComparer.OrdinalIgnoreCase)
        {
            ["teh"] = "the", ["adn"] = "and", ["recieve"] = "receive", ["seperate"] = "separate",
            ["occured"] = "occurred", ["accross"] = "across", ["definately"] = "definitely",
            ["thier"] = "their", ["alot"] = "a lot", ["acheive"] = "achieve", ["enviroment"] = "environment",
            ["sucessful"] = "successful", ["managment"] = "management", ["neccessary"] = "necessary"
        }, new(StringComparer.OrdinalIgnoreCase)
        {
            ["quick"] = ["fast", "rapid"], ["help"] = ["assist", "support"], ["start"] = ["begin", "commence"]
        }),
        ["fr"] = new(new(StringComparer.OrdinalIgnoreCase)
        {
            ["acceuil"] = "accueil", ["addresse"] = "adresse", ["parmis"] = "parmi", ["aujourdhui"] = "aujourd’hui",
            ["developpement"] = "développement", ["environement"] = "environnement"
        }, new(StringComparer.OrdinalIgnoreCase)
        {
            ["rapide"] = ["prompt", "vif"], ["commencer"] = ["débuter", "entamer"]
        }),
        ["de"] = new(new(StringComparer.OrdinalIgnoreCase)
        {
            ["Standart"] = "Standard", ["Rythmus"] = "Rhythmus", ["nähmlich"] = "nämlich", ["Addresse"] = "Adresse",
            ["agressiv"] = "aggressiv"
        }, new(StringComparer.OrdinalIgnoreCase) { ["schnell"] = ["rasch", "zügig"] }),
        ["es"] = new(new(StringComparer.OrdinalIgnoreCase)
        {
            ["haver"] = "haber", ["exepción"] = "excepción", ["desición"] = "decisión", ["atravez"] = "a través",
            ["definitibamente"] = "definitivamente"
        }, new(StringComparer.OrdinalIgnoreCase) { ["rápido"] = ["veloz", "ágil"] })
    };

    private static readonly HashSet<string> EnglishRepetitionWords = new(StringComparer.OrdinalIgnoreCase)
        { "the", "and", "for", "with", "of", "to", "a", "an" };
    private static readonly HashSet<string> FrenchMarkers = new(StringComparer.OrdinalIgnoreCase)
        { "bonjour", "avec", "dans", "pour", "nous", "vous", "une", "des", "les", "est" };
    private static readonly HashSet<string> GermanMarkers = new(StringComparer.OrdinalIgnoreCase)
        { "der", "die", "das", "ein", "eine", "mit", "für", "und", "nicht", "ist", "wir" };
    private static readonly HashSet<string> SpanishMarkers = new(StringComparer.OrdinalIgnoreCase)
        { "hola", "para", "con", "una", "los", "las", "del", "está", "están", "gracias" };

    private OfflineWordProofingProvider() { }

    public WordProofingFeatures GetFeatures(string language) => WordSdk.PrimaryLanguage(language).ToLowerInvariant() switch
    {
        "en" => WordProofingFeatures.All,
        "fr" or "de" or "es" => WordProofingFeatures.Spelling | WordProofingFeatures.AutoCorrection | WordProofingFeatures.Synonyms,
        "zh" => WordProofingFeatures.Grammar,
        _ => WordProofingFeatures.None
    };

    public ValueTask<string?> DetectLanguageAsync(string sample, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int han = 0, kana = 0, hangul = 0, cyrillic = 0, latin = 0;
        foreach (var rune in sample.EnumerateRunes())
        {
            int value = rune.Value;
            if (value is >= 0x3400 and <= 0x9FFF or >= 0x20000 and <= 0x323AF) han++;
            else if (value is >= 0x3040 and <= 0x30FF) kana++;
            else if (value is >= 0xAC00 and <= 0xD7AF or >= 0x1100 and <= 0x11FF) hangul++;
            else if (value is >= 0x0400 and <= 0x052F) cyrillic++;
            else if (value <= 0x024F && Rune.IsLetter(rune)) latin++;
        }
        if (kana > 0 && kana + han >= latin / 2) return new("ja");
        if (hangul > 0 && hangul >= latin / 2) return new("ko");
        if (han > 0 && han >= latin / 2) return new("zh");
        if (cyrillic > 0 && cyrillic >= latin / 2) return new("ru");
        if (latin == 0) return new((string?)null);

        int french = 0, german = sample.Contains('ß') ? 2 : 0, spanish = sample.Contains('¿') || sample.Contains('¡') ? 2 : 0;
        foreach (var token in Words(sample))
        {
            if (FrenchMarkers.Contains(token.Word)) french++;
            if (GermanMarkers.Contains(token.Word)) german++;
            if (SpanishMarkers.Contains(token.Word)) spanish++;
        }
        if (german > french && german > spanish) return new("de");
        if (spanish > french && spanish > german) return new("es");
        if (french > german && french > spanish) return new("fr");
        return new("en");
    }

    public ValueTask<ImmutableArray<WordProofingFinding>> InspectAsync(WordProofingSegment segment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string language = WordSdk.PrimaryLanguage(segment.Language).ToLowerInvariant();
        var features = segment.Features & GetFeatures(language);
        var results = ImmutableArray.CreateBuilder<WordProofingFinding>();
        if (language == "zh" && features.HasFlag(WordProofingFeatures.Grammar))
        {
            for (int index = 1; index < segment.Text.Length; index++)
            {
                char current = segment.Text[index];
                if (current is '，' or '。' or '、' or '；' && current == segment.Text[index - 1])
                    results.Add(new(index, 1, TextProofingKind.Grammar, "offline.repeated-punctuation", "相同的标点连续出现。", [""]));
            }
        }
        if (!Languages.TryGetValue(language, out var rules)) return new(results.ToImmutable());
        string text = segment.Text;
        (int Start, string Word)? previous = null;
        foreach (var token in Words(text))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string word = token.Word;
            bool spelling = features.HasFlag(WordProofingFeatures.Spelling);
            if ((spelling || features.HasFlag(WordProofingFeatures.AutoCorrection)) && rules.Corrections.TryGetValue(word, out var replacement))
                results.Add(new(token.Start, word.Length, spelling ? TextProofingKind.Spelling : TextProofingKind.AutoCorrection,
                    "offline.common-spelling", "本地词典中的常见拼写错误。", [MatchCase(word, replacement)]));
            if (features.HasFlag(WordProofingFeatures.Synonyms) && rules.Synonyms.TryGetValue(word, out var synonyms))
                results.Add(new(token.Start, word.Length, TextProofingKind.Synonym, "offline.synonym", "可按句意选择同义词。",
                    synonyms.Select(value => MatchCase(word, value)).ToImmutableArray()));
            if (language == "en" && features.HasFlag(WordProofingFeatures.Grammar) && previous is { } prior &&
                EnglishRepetitionWords.Contains(word) && word.Equals(prior.Word, StringComparison.OrdinalIgnoreCase))
            {
                int whitespace = prior.Start + prior.Word.Length;
                if (text.AsSpan(whitespace, token.Start - whitespace).Trim().IsEmpty && !text.AsSpan(whitespace, token.Start - whitespace).Contains('\n'))
                    results.Add(new(whitespace, token.Start + word.Length - whitespace, TextProofingKind.Grammar,
                        "offline.repeated-word", "相邻位置重复使用了同一个词。", [""]));
            }
            previous = token;
        }
        return new(results.ToImmutable());
    }

    private static string MatchCase(string word, string replacement)
    {
        if (word.Length > 1 && word.All(char.IsUpper)) return replacement.ToUpperInvariant();
        if (char.IsUpper(word[0])) return char.ToUpperInvariant(replacement[0]) + replacement[1..];
        return char.ToLowerInvariant(replacement[0]) + replacement[1..];
    }

    private static IEnumerable<(int Start, string Word)> Words(string text)
    {
        int offset = 0, start = -1;
        foreach (var rune in text.EnumerateRunes())
        {
            bool graphemeComponent = Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
            if (Rune.IsLetter(rune) || start >= 0 && graphemeComponent)
            {
                if (start < 0) start = offset;
            }
            else if (start >= 0)
            {
                yield return (start, text[start..offset]);
                start = -1;
            }
            offset += rune.Utf16SequenceLength;
        }
        if (start >= 0) yield return (start, text[start..]);
    }
}
