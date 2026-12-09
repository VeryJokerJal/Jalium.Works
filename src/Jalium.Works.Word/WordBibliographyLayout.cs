using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal sealed class WordBibliographyLayout
{
    private readonly WordBibliographyStyle? _style;
    private readonly Dictionary<string, WordBibliographySource> _sources;
    private readonly Dictionary<string, int> _numbers;
    private readonly Dictionary<string, string> _dates = new(StringComparer.OrdinalIgnoreCase);
    private readonly WordBibliographySource[] _sorted;

    internal WordBibliographyLayout(WordBibliographyStore store, IEnumerable<TextParagraph> paragraphs)
    {
        _style = store.Style.BuiltIn;
        var sources = store.Sources.DistinctBy(source => source.Tag, StringComparer.OrdinalIgnoreCase).ToArray();
        _sources = sources.ToDictionary(source => source.Tag, StringComparer.OrdinalIgnoreCase);
        var tags = paragraphs.SelectMany(paragraph => TextFields.Visible(paragraph.Fields)).SelectMany(WordCitationCode.ReferencedTags)
            .Where(_sources.ContainsKey).Concat(sources.Select(source => source.Tag)).Distinct(StringComparer.OrdinalIgnoreCase);
        _numbers = tags.Select((tag, index) => (tag, number: index + 1)).ToDictionary(item => item.tag, item => item.number, StringComparer.OrdinalIgnoreCase);
        _sorted = _style == WordBibliographyStyle.Ieee
            ? sources.OrderBy(source => _numbers[source.Tag]).ToArray()
            : sources.OrderBy(AuthorKey, StringComparer.OrdinalIgnoreCase)
                .ThenBy(source => Meta(source, "Year"), StringComparer.Ordinal)
                .ThenBy(source => source.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var group in _sorted.GroupBy(source => (AuthorKey(source).ToUpperInvariant(), Meta(source, "Year"))))
        {
            var entries = group.ToArray();
            for (int index = 0; index < entries.Length; index++)
                _dates.Add(entries[index].Tag, (group.Key.Item2 ?? "n.d.") + (entries.Length == 1 ? "" : YearSuffix(index + 1)));
        }
    }

    internal string? Citation(WordCitationCode code)
    {
        if (_style is null || !English(code.Locale)) return null;
        var parts = new List<string>(code.Sources.Length);
        foreach (var citation in code.Sources)
        {
            if (!_sources.TryGetValue(citation.Tag, out var source)) return "错误！未找到文献来源。";
            if (!English(Meta(source, "LCID"))) return null;
            string? pages = citation.Pages is { Length: > 0 } page
                ? (page.IndexOfAny(['-', '–', '—', ',', '、']) < 0 ? "p. " : "pp. ") + page : null;
            string? volume = citation.Volume is { Length: > 0 } vol ? "vol. " + vol : null;
            if (_style == WordBibliographyStyle.Ieee)
            {
                parts.Add(Join(", ", _numbers[source.Tag].ToString(CultureInfo.InvariantCulture), volume, pages));
                continue;
            }
            string? person = citation.OmitAuthor ? null : ShortAuthor(source, citation.OmitTitle);
            string? year = citation.OmitYear ? null : _dates[source.Tag];
            parts.Add(citation.Prefix + Join(", ", person, year, volume, pages) + citation.Suffix);
        }
        return _style == WordBibliographyStyle.Ieee ? "[" + string.Join(", ", parts) + "]" : "(" + string.Join("; ", parts) + ")";
    }

    internal ImmutableArray<WordBibliographyRow>? Bibliography(WordBibliographyCode code)
    {
        if (_style is null || !English(code.FilterLocale ?? code.Locale)) return null;
        var filter = Locale(code.FilterLocale);
        var tags = code.Tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = ImmutableArray.CreateBuilder<WordBibliographyRow>();
        foreach (var source in _sorted)
        {
            if (tags.Count > 0 && !tags.Contains(source.Tag) || filter is { } locale && (Locale(Meta(source, "LCID")) ?? 1033) != locale)
                continue;
            if (!English(Meta(source, "LCID")) || MakeRow(source) is not { } row) return null;
            if (row.Text.Length > DocumentValidation.MaximumParagraphCharacters) return null;
            rows.Add(row);
        }
        return rows.ToImmutable();
    }

    private WordBibliographyRow? MakeRow(WordBibliographySource source)
    {
        if (string.IsNullOrWhiteSpace(source.Title)) return null;
        return _style == WordBibliographyStyle.Ieee ? Ieee(source) : Apa(source);
    }

    private WordBibliographyRow? Apa(WordBibliographySource source)
    {
        string title = source.Title.Trim();
        string authors = Authors(source, ieee: false);
        string year = _dates[source.Tag];
        string prefix = authors.Length == 0 ? "" : End(authors) + " ";
        string date = "(" + year + "). ";
        string? city = Meta(source, "City"), publisher = Meta(source, "Publisher");
        string? journal = Meta(source, "JournalName") ?? Meta(source, "PeriodicalTitle");
        string? volume = Meta(source, "Volume"), issue = Meta(source, "Issue"), pages = Meta(source, "Pages");
        string? url = Meta(source, "URL"), standard = Meta(source, "StandardNumber");
        string? doi = standard is { } identifier && (identifier.StartsWith("10.", StringComparison.Ordinal) ||
            identifier.StartsWith("doi:", StringComparison.OrdinalIgnoreCase)) ? identifier : null;
        string location = Join(": ", city, publisher);
        string reference = doi is not null ? (doi.StartsWith("doi:", StringComparison.OrdinalIgnoreCase) ? doi : "doi:" + doi) :
            url is not null ? "Retrieved from " + url : "";
        switch (source.SourceType)
        {
            case "Book":
            case "Report":
                string edition = Meta(source, "Edition") is { } version ? " (" + Ordinal(version) + " ed.)" : "";
                if (source.SourceType == "Report")
                    location = Join(": ", city, Meta(source, "Institution") ?? Meta(source, "Department") ?? publisher);
                var details = Join(" ", End(edition.TrimStart()), authors.Length == 0 ? date.Trim() : null, End(location), reference);
                return WordBibliographyRow.Compose(authors.Length == 0 ? "" : prefix + date, title, details, period: edition.Length == 0);
            case "JournalArticle":
            case "ArticleInAPeriodical":
                string start = authors.Length == 0 ? End(title) + " " + date : prefix + date + End(title) + " ";
                string issuePages = (issue is null ? "" : "(" + issue + ")") + (pages is null ? "" : ", " + pages);
                string periodical = Join(", ", journal, volume);
                return WordBibliographyRow.Compose(start, periodical, End(issuePages) + (reference.Length > 0 ? " " + reference : ""),
                    period: issuePages.Length == 0, spaceAfter: issuePages.Length == 0);
            case "InternetSite":
            case "DocumentFromInternetSite":
                string site = Meta(source, "InternetSiteTitle") ?? "";
                return authors.Length == 0
                    ? WordBibliographyRow.Compose("", title, Join(" ", date.Trim(), End(site), reference), period: true)
                    : WordBibliographyRow.Compose(prefix + date, title, Join(" ", End(site), reference), period: true);
            case "ConferenceProceedings":
                return WordBibliographyRow.Compose(prefix + date + End(title) + " ", Meta(source, "ConferenceName") ?? "",
                    Join(" ", End(location), reference), period: true);
            default: return null;
        }
    }

    private WordBibliographyRow? Ieee(WordBibliographySource source)
    {
        string title = source.Title.Trim();
        string authors = Authors(source, ieee: true);
        string prefix = "[" + _numbers[source.Tag].ToString(CultureInfo.InvariantCulture) + "]\t" +
            (authors.Length == 0 ? "" : authors + ", ");
        string? year = Meta(source, "Year"), publisher = Meta(source, "Publisher");
        string? city = Meta(source, "City"), volume = Meta(source, "Volume"), issue = Meta(source, "Issue");
        string? pages = Meta(source, "Pages"), url = Meta(source, "URL");
        string location = Join(": ", city, publisher);
        switch (source.SourceType)
        {
            case "Book":
            case "Report":
                if (source.SourceType == "Report") location = Join(": ", city, Meta(source, "Institution") ?? publisher);
                string? edition = Meta(source, "Edition") is { } version ? Ordinal(version) + " ed." : null;
                return WordBibliographyRow.Compose(prefix, title, End(Join(", ", edition, location, year)), comma: true);
            case "JournalArticle":
            case "ArticleInAPeriodical":
                return WordBibliographyRow.Compose(prefix + "“" + title + ",” ", Meta(source, "JournalName") ?? Meta(source, "PeriodicalTitle") ?? "",
                    End(Join(", ", volume is null ? null : "vol. " + volume, issue is null ? null : "no. " + issue,
                        pages is null ? null : "pp. " + pages, year)), comma: true);
            case "InternetSite":
            case "DocumentFromInternetSite":
                return new(prefix + End(Join(", ", "“" + title + "”", Meta(source, "InternetSiteTitle"), year)) +
                    (url is null ? "" : " [Online]. Available: " + url));
            case "ConferenceProceedings":
                return WordBibliographyRow.Compose(prefix + "“" + title + ",” in ", Meta(source, "ConferenceName") ?? "",
                    End(Join(", ", city, year, pages is null ? null : "pp. " + pages)), comma: true);
            default: return null;
        }
    }

    private static string Authors(WordBibliographySource source, bool ieee)
    {
        if (source.Organization is { Length: > 0 } corporate) return corporate;
        var authors = source.Authors.Select(author =>
        {
            if (string.IsNullOrWhiteSpace(author.FamilyName)) return author.GivenName ?? "";
            string initials = Initials(author.GivenName, author.MiddleName);
            return ieee ? Join(" ", initials, author.FamilyName) : Join(", ", author.FamilyName, initials);
        }).ToArray();
        if (authors.Length <= 1) return authors.FirstOrDefault() ?? "";
        if (ieee) return authors.Length > 6 ? authors[0] + " et al." :
            string.Join(", ", authors[..^1]) + (authors.Length > 2 ? ", and " : " and ") + authors[^1];
        if (authors.Length > 7) return string.Join(", ", authors[..6]) + ", … " + authors[^1];
        return string.Join(", ", authors[..^1]) + ", & " + authors[^1];
    }

    private static string ShortAuthor(WordBibliographySource source, bool omitTitle)
    {
        if (source.Organization is { Length: > 0 } name) return name;
        return source.Authors.Length switch
        {
            0 => omitTitle ? "" : Meta(source, "ShortTitle") ?? source.Title,
            1 => Surname(source.Authors[0]),
            2 => Surname(source.Authors[0]) + " & " + Surname(source.Authors[1]),
            _ => Surname(source.Authors[0]) + " et al."
        };
    }

    private static string Surname(WordBibliographyAuthor person) =>
        string.IsNullOrWhiteSpace(person.FamilyName) ? person.GivenName ?? "" : person.FamilyName;

    private static string Initials(params string?[] names) => string.Join(' ', names.OfType<string>()
        .SelectMany(name => name.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        .Select(name => string.Join('-', name.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => StringInfo.GetNextTextElement(part).ToUpperInvariant() + "."))));

    private static string AuthorKey(WordBibliographySource source) => source.Organization ??
        (source.Authors.IsEmpty ? source.Title : string.Join("\u001f", source.Authors.Select(person =>
            Join("\u001f", person.FamilyName, person.GivenName, person.MiddleName))));

    private static string YearSuffix(int number)
    {
        string suffix = "";
        for (; number > 0; number = (number - 1) / 26) suffix = (char)('a' + (number - 1) % 26) + suffix;
        return suffix;
    }

    private static string Ordinal(string version)
    {
        if (!int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out int number)) return version;
        return version + (number % 100 is 11 or 12 or 13 ? "th" : (number % 10) switch
        {
            1 => "st", 2 => "nd", 3 => "rd", _ => "th"
        });
    }

    private static string? Meta(WordBibliographySource source, string key) =>
        source.Metadata.GetValueOrDefault(key) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string Join(string separator, params string?[] parts) => string.Join(separator, parts.Where(part => !string.IsNullOrEmpty(part)));
    private static string End(string text) => text.Length == 0 || text[^1] is '.' or '?' or '!' ? text : text + ".";
    private static int? Locale(string? value)
    {
        try { return value is null or "0" ? null : WordBibliographyCode.Language(value); }
        catch (CultureNotFoundException) { return -1; }
    }
    private static bool English(string? value) => Locale(value) is null or 1033;
}

internal sealed record WordBibliographyRow(string Text, int ItalicStart = 0, int ItalicLength = 0)
{
    internal static WordBibliographyRow Compose(string prefix, string title, string suffix, bool period = false, bool comma = false,
        bool spaceAfter = true)
    {
        if (title.Length > 0 && period && title[^1] is not ('.' or '?' or '!')) title += ".";
        string join = suffix.Length == 0 || title.Length == 0 || !spaceAfter ? "" : comma ? ", " : " ";
        string result = (prefix + title + join + suffix).TrimEnd();
        if (comma && suffix.Length == 0 && title.Length > 0 && result[^1] is not ('.' or '?' or '!')) result += ".";
        return new(result, prefix.Length, title.Length);
    }
}
