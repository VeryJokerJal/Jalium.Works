using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal enum WordFieldKind { Page, PageCount, Date, Time, Reference, PageReference, NumberReference, Contents, ContentsMark, Sequence, Directory, Citation, Bibliography }

internal sealed record WordFieldCode(WordFieldKind Kind, string? Target = null, int FirstLevel = 1, int LastLevel = 3,
    bool IncludeHeadings = true, bool IncludeMarks = false, bool Hyperlinks = false, string? MarkType = null,
    TextListFormat NumberFormat = TextListFormat.Decimal, int? ResetNumber = null, bool RepeatNumber = false, int RestartHeading = 0, WordDirectoryCode? Directory = null)
{
    internal WordContentsRule? ContentsRule { get; init; }
    internal WordCitationCode? Citation { get; init; }
    internal WordBibliographyCode? Bibliography { get; init; }

    internal static WordFieldCode? Parse(TextFieldDefinition definition)
    {
        if (TextReferenceFields.Words(definition) is not { Count: > 0 } words) return null;
        string type = words[0].ToUpperInvariant();
        if (type == "CITATION")
            return WordCitationCode.Parse(words) is { } citation ? new(WordFieldKind.Citation) { Citation = citation } : null;
        if (type == "BIBLIOGRAPHY")
            return WordBibliographyCode.Parse(words) is { } bibliography ? new(WordFieldKind.Bibliography) { Bibliography = bibliography } : null;
        if (type is "INDEX" or "TOA")
            return WordDirectoryCode.Parse(definition) is { } directory ? new(WordFieldKind.Directory, Directory: directory) : null;
        if (words.Count == 1)
            return type switch
            {
                "PAGE" => new(WordFieldKind.Page), "NUMPAGES" => new(WordFieldKind.PageCount),
                "DATE" => new(WordFieldKind.Date), "TIME" => new(WordFieldKind.Time),
                "TOC" => new(WordFieldKind.Contents), _ => null
            };
        if (TextReferenceFields.Read(words) is { } reference)
            return new(reference.Kind switch
            {
                TextReferenceKind.Page => WordFieldKind.PageReference,
                TextReferenceKind.Number => WordFieldKind.NumberReference,
                _ => WordFieldKind.Reference
            }, reference.Name, Hyperlinks: reference.Link);
        if (type == "SEQ" && TextNavigation.IsBookmarkName(words[1]) && char.IsLetter(words[1][0])) return Sequence(words);
        if (type == "TOC") return Contents(words);
        if (type == "TC" && !string.IsNullOrWhiteSpace(words[1]) && !words[1].Any(char.IsControl)) return Mark(words);
        return null;
    }

    private static WordFieldCode? Contents(List<string> words)
    {
        int first = 1, last = 3, firstEntry = 1, lastEntry = 9;
        bool outline = false, links = false, marks = false;
        string? markType = null, bookmark = null;
        var styles = ImmutableDictionary<string, int>.Empty;
        var switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 1; index < words.Count; index++)
        {
            if (!switches.Add(words[index])) return null;
            switch (words[index].ToLowerInvariant())
            {
                case @"\o" when index + 1 < words.Count:
                    var range = words[++index].Split('-');
                    if (range.Length != 2 || !Level(range[0], out first) || !Level(range[1], out last) || first > last) return null;
                    outline = true;
                    break;
                case @"\u": outline = true; break;
                case @"\h": links = true; break;
                case @"\z": break;
                case @"\b" when index + 1 < words.Count && TextNavigation.IsBookmarkName(words[index + 1]):
                    bookmark = words[++index];
                    break;
                case @"\t" when index + 1 < words.Count && WordContentsRule.TryReadStyles(words[index + 1], out styles):
                    index++;
                    break;
                case @"\l" when index + 1 < words.Count:
                    var levels = words[++index].Split('-');
                    if (levels.Length != 2 || !Level(levels[0], out firstEntry) || !Level(levels[1], out lastEntry) || firstEntry > lastEntry)
                        return null;
                    marks = true;
                    break;
                case @"\f":
                    marks = true;
                    (firstEntry, lastEntry) = (1, 9);
                    if (index + 1 < words.Count && !words[index + 1].StartsWith('\\'))
                    {
                        markType = words[++index];
                        if (!IsType(markType)) return null;
                    }
                    break;
                default: return null;
            }
        }
        return new(WordFieldKind.Contents, FirstLevel: first, LastLevel: last, IncludeHeadings: outline || !marks && styles.IsEmpty,
            IncludeMarks: marks, Hyperlinks: links, MarkType: markType)
        {
            ContentsRule = new(bookmark, styles, firstEntry, lastEntry)
        };
    }

    private static WordFieldCode? Mark(List<string> words)
    {
        int level = 1;
        string? kind = null;
        for (int index = 2; index < words.Count; index++)
        {
            switch (words[index].ToLowerInvariant())
            {
                case @"\l" when index + 1 < words.Count && Level(words[index + 1], out level): index++; break;
                case @"\f" when index + 1 < words.Count && IsType(words[index + 1]): kind = words[++index]; break;
                default: return null;
            }
        }
        return new(WordFieldKind.ContentsMark, words[1], level, level, MarkType: kind);
    }

    private static bool IsType(string text) => text.Length == 1 && char.IsAsciiLetter(text[0]);
    private static bool Level(string value, out int level) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out level) && level is >= 1 and <= 9;

    private static WordFieldCode? Sequence(List<string> words)
    {
        int? reset = null;
        int restart = 0;
        bool repeat = false, numbered = false;
        var format = TextListFormat.Decimal;
        for (int index = 2; index < words.Count; index++)
        {
            switch (words[index].ToLowerInvariant())
            {
                case @"\n" when !numbered: numbered = true; break;
                case @"\c" when !numbered: repeat = true; numbered = true; break;
                case @"\r" when !numbered && index + 1 < words.Count &&
                    int.TryParse(words[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number <= 32767:
                    reset = number; numbered = true; index++; break;
                case @"\s" when restart == 0 && index + 1 < words.Count && Level(words[index + 1], out restart): index++; break;
                case @"\*" when index + 1 < words.Count:
                    format = words[++index] switch
                    {
                        "ROMAN" => TextListFormat.UpperRoman, "roman" => TextListFormat.LowerRoman,
                        "ALPHABETIC" => TextListFormat.UpperLetter, "alphabetic" => TextListFormat.LowerLetter,
                        var value when value.Equals("Arabic", StringComparison.OrdinalIgnoreCase) => TextListFormat.Decimal,
                        _ => TextListFormat.None
                    };
                    if (format == TextListFormat.None) return null;
                    break;
                default: return null;
            }
        }
        return new(WordFieldKind.Sequence, words[1], NumberFormat: format, ResetNumber: reset,
            RepeatNumber: repeat, RestartHeading: restart);
    }
}
