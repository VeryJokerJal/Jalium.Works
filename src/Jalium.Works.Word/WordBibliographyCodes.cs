using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed record WordCitationSource(string Tag)
{
    public string? Pages { get; init; }
    public string? Volume { get; init; }
    public string? Prefix { get; init; }
    public string? Suffix { get; init; }
    public bool OmitAuthor { get; init; }
    public bool OmitTitle { get; init; }
    public bool OmitYear { get; init; }
}

public sealed record WordCitationInfo(Guid Id, TextRangePoint Position, ImmutableArray<WordCitationSource> Sources,
    string CachedResult, bool Locked);

internal sealed record WordCitationCode(ImmutableArray<WordCitationSource> Sources, string? Locale = null)
{
    internal static WordCitationCode? Parse(IReadOnlyList<string> words)
    {
        if (words.Count < 2 || !Tag(words[1])) return null;
        var sources = ImmutableArray.CreateBuilder<WordCitationSource>();
        var source = new WordCitationSource(words[1]);
        string? locale = null;
        for (int index = 2; index < words.Count; index++)
        {
            string option = words[index].ToLowerInvariant();
            if (option == @"\m" && Value(words, index, out string? tag) && Tag(tag!))
            {
                sources.Add(source);
                source = new(tag!);
                index++;
                continue;
            }
            if (option == @"\l" && locale is null && Value(words, index, out locale)) { index++; continue; }
            switch (option)
            {
                case @"\a" when !source.OmitAuthor: source = source with { OmitAuthor = true }; break;
                case @"\t" when !source.OmitTitle: source = source with { OmitTitle = true }; break;
                case @"\y" when !source.OmitYear: source = source with { OmitYear = true }; break;
                case @"\p" when source.Pages is null && Value(words, index, out var pages): source = source with { Pages = pages }; index++; break;
                case @"\v" when source.Volume is null && Value(words, index, out var volume): source = source with { Volume = volume }; index++; break;
                case @"\f" when source.Prefix is null && Value(words, index, out var prefix): source = source with { Prefix = prefix }; index++; break;
                case @"\s" when source.Suffix is null && Value(words, index, out var suffix): source = source with { Suffix = suffix }; index++; break;
                default: return null;
            }
        }
        sources.Add(source);
        return new(sources.ToImmutable(), locale);
    }

    internal static string Author(ImmutableArray<WordCitationSource> sources)
    {
        if (sources.IsDefaultOrEmpty || sources.Length > 50 || sources.Any(source => source is null ||
            !WordBibliographyStore.ValidTag(source.Tag) || !Literal(source.Pages) || !Literal(source.Volume) ||
            !Literal(source.Prefix) || !Literal(source.Suffix)))
            throw new ArgumentException("请提供有效的文献标识和引文选项。", nameof(sources));
        var code = new StringBuilder(" CITATION ").Append(sources[0].Tag).Append(@" \l 1033");
        for (int index = 0; index < sources.Length; index++)
        {
            var source = sources[index];
            if (index > 0) code.Append(@" \m ").Append(source.Tag);
            if (source.OmitAuthor) code.Append(@" \a");
            if (source.OmitTitle) code.Append(@" \t");
            if (source.OmitYear) code.Append(@" \y");
            Option(@"\p", source.Pages);
            Option(@"\v", source.Volume);
            Option(@"\f", source.Prefix);
            Option(@"\s", source.Suffix);
        }
        if (code.Length >= TextFields.MaximumCodeLength) throw new ArgumentException("引文选项超出域代码长度。", nameof(sources));
        return code.Append(' ').ToString();

        void Option(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value)) code.Append(' ').Append(key).Append(" \"").Append(value).Append('"');
        }
    }

    internal static IEnumerable<string> ReferencedTags(TextField field)
    {
        if (!TextBibliography.IsCitation(field.Definition.Code) || TextReferenceFields.Words(field.Definition) is not { Count: >= 2 } words)
            yield break;
        yield return words[1];
        for (int index = 2; index + 1 < words.Count; index++)
            if (words[index].Equals(@"\m", StringComparison.OrdinalIgnoreCase)) yield return words[++index];
    }

    internal static bool Value(IReadOnlyList<string> words, int index, out string? value)
    {
        value = index + 1 < words.Count && !words[index + 1].StartsWith('\\') ? words[index + 1] : null;
        return value is not null;
    }

    private static bool Tag(string tag) => tag.Length > 0 && !tag.StartsWith('\\') && !tag.Any(char.IsControl);
    private static bool Literal(string? value) => WordBibliographyStore.ValidText(value) && (value is null || !value.Contains('"') && !value.StartsWith('\\'));
}

internal sealed record WordBibliographyCode(ImmutableArray<string> Tags, string? Locale = null, string? FilterLocale = null)
{
    internal static WordBibliographyCode? Parse(IReadOnlyList<string> words)
    {
        var tags = ImmutableArray.CreateBuilder<string>();
        string? locale = null, filter = null;
        bool filtered = false;
        for (int index = 1; index < words.Count; index++)
        {
            switch (words[index].ToLowerInvariant())
            {
                case @"\m" when WordCitationCode.Value(words, index, out var tag):
                    tags.Add(tag!);
                    index++;
                    break;
                case @"\l" when locale is null && WordCitationCode.Value(words, index, out locale): index++; break;
                case @"\f" when !filtered:
                    filtered = true;
                    if (WordCitationCode.Value(words, index, out filter)) index++;
                    break;
                default: return null;
            }
        }
        return new(tags.ToImmutable(), locale, filtered ? filter ?? locale ?? "1033" : null);
    }

    internal static string Author(ImmutableArray<string> tags)
    {
        if (!tags.IsDefault && tags.Any(tag => !WordBibliographyStore.ValidTag(tag)))
            throw new ArgumentException("参考文献表中的来源标识无效。", nameof(tags));
        var code = new StringBuilder(" BIBLIOGRAPHY");
        if (!tags.IsDefault)
            foreach (string tag in tags.Distinct(StringComparer.OrdinalIgnoreCase)) code.Append(@" \m ").Append(tag);
        if (code.Length >= TextFields.MaximumCodeLength) throw new ArgumentException("来源标识超出域代码长度。", nameof(tags));
        return code.Append(' ').ToString();
    }

    internal static int? Language(string? value)
    {
        if (value is null) return null;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int lcid)) return lcid;
        return CultureInfo.GetCultureInfoByIetfLanguageTag(value).LCID;
    }
}
