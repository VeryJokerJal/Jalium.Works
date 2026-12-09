using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public enum WordDirectoryKind { Index, TableOfAuthorities }

public sealed record WordIndexEntry(ImmutableArray<string> Levels, string? PageRangeBookmark = null,
    string? CrossReference = null, string Identifier = "I")
{
    public WordIndexEntry(string mainEntry, string? subentry = null, string? pageRangeBookmark = null,
        string? crossReference = null)
        : this(subentry is null ? [mainEntry] : [mainEntry, subentry], pageRangeBookmark, crossReference) { }
}

public sealed record WordAuthorityCitation(string ShortCitation, string? FullCitation = null, int? Category = null,
    string? PageRangeBookmark = null);

public sealed record WordDirectoryMark(Guid Id, TextRangePoint Position, WordIndexEntry? IndexEntry, WordAuthorityCitation? Citation);

internal sealed record WordDirectoryCode(WordDirectoryKind Kind, int Category, string? Scope, string Identifier,
    StringComparer Alphabetical, string EntrySeparator, string RangeSeparator, string PageSeparator, string CrossReferenceSeparator,
    bool Heading, bool Passim)
{
    internal static WordDirectoryCode? Parse(TextFieldDefinition definition)
    {
        if (!definition.Arguments.IsEmpty || TextFields.InstructionTokens(definition.Code) is not { Count: > 0 } words)
            return null;
        string type = words[0].ToUpperInvariant();
        if (type is not ("INDEX" or "TOA")) return null;
        bool index = type == "INDEX", heading = false, passim = false;
        int category = 0;
        string? scope = null;
        string identifier = "I", entry = index ? ", " : "\t", range = "–", page = ", ", cross = ". ";
        var alphabetical = StringComparer.Create(CultureInfo.CurrentCulture, true);
        var switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int position = 1;
        for (; position < words.Count; position++)
        {
            string option = words[position].ToLowerInvariant();
            if (!switches.Add(option)) return null;
            switch (option)
            {
                case @"\b" when Next(out string name) && TextNavigation.IsBookmarkName(name): scope = name; break;
                case @"\c" when Next(out string group) && int.TryParse(group, NumberStyles.None, CultureInfo.InvariantCulture, out int number):
                    if (index ? number is < 1 or > 4 : number is < 1 or > 16) return null;
                    category = index ? 0 : number;
                    break;
                case @"\e" when Next(out string entryValue) && Separator(entryValue): entry = entryValue; break;
                case @"\g" when Next(out string rangeValue) && Separator(rangeValue): range = rangeValue; break;
                case @"\l" when Next(out string pageValue) && Separator(pageValue): page = pageValue; break;
                case @"\k" when index && Next(out string crossValue) && Separator(crossValue): cross = crossValue; break;
                case @"\f" when index && Next(out string id) && ValidIdentifier(id): identifier = id; break;
                case @"\f" when !index: break;
                case @"\h" when !index: heading = true; break;
                case @"\p" when !index: passim = true; break;
                case @"\o" when index && Next(out string order) && order.Equals("S", StringComparison.OrdinalIgnoreCase): break;
                case @"\z" when index && Next(out string language) &&
                    int.TryParse(language, NumberStyles.None, CultureInfo.InvariantCulture, out int lcid):
                    try { alphabetical = StringComparer.Create(CultureInfo.GetCultureInfo(lcid), true); }
                    catch (CultureNotFoundException) { return null; }
                    break;
                default: return null;
            }
        }

        if (!index && category == 0) return null;
        return new(index ? WordDirectoryKind.Index : WordDirectoryKind.TableOfAuthorities, category, scope, identifier,
            alphabetical, entry, range, page, cross, heading, passim);

        bool Next(out string value)
        {
            value = ++position < words.Count ? words[position] : "";
            return position < words.Count;
        }

        static bool Separator(string value) => value.Length <= 5 && value.All(character => !char.IsControl(character) || character == '\t');
    }

    internal static WordDirectoryMark? ReadMark(TextParagraph paragraph, TextField field)
    {
        var definition = field.Definition;
        if (definition.HasResult || !definition.Arguments.IsEmpty ||
            TextFields.InstructionTokens(definition.Code) is not { Count: > 1 } words)
            return null;
        string operation = words[0].ToUpperInvariant();
        if (operation is not ("XE" or "TA")) return null;

        bool index = operation == "XE";
        var levels = index ? Levels(words[1]) : [];
        if (index && !ValidLevels(levels)) return null;
        string? bookmark = null, cross = null, longCitation = null, shortCitation = null;
        string identifier = "I";
        int? category = null;
        var switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int position = index ? 2 : 1; position < words.Count; position++)
        {
            string option = words[position].ToLowerInvariant();
            if (!switches.Add(option)) return null;
            switch (option)
            {
                case @"\b" or @"\i": break;
                case @"\r" when position + 1 < words.Count && TextNavigation.IsBookmarkName(words[position + 1]):
                    bookmark = words[++position];
                    break;
                case @"\f" when index && position + 1 < words.Count && ValidIdentifier(words[position + 1]):
                    identifier = words[++position];
                    break;
                case @"\t" when index && position + 1 < words.Count && ValidLabel(words[position + 1]):
                    cross = words[++position];
                    break;
                case @"\l" when !index && position + 1 < words.Count && ValidLabel(words[position + 1]):
                    longCitation = words[++position];
                    break;
                case @"\s" when !index && position + 1 < words.Count && ValidLabel(words[position + 1]):
                    shortCitation = words[++position];
                    break;
                case @"\c" when !index && position + 1 < words.Count &&
                    int.TryParse(words[position + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int group) && group is >= 1 and <= 16:
                    category = group;
                    position++;
                    break;
                default: return null;
            }
        }

        TextRangePoint at = new(paragraph.Id, field.Start);
        return index ? new(field.Id, at, new WordIndexEntry(levels, bookmark, cross, identifier), null)
            : shortCitation is not null || longCitation is not null
                ? new(field.Id, at, null, new(shortCitation ?? longCitation!, longCitation, category, bookmark)) : null;
    }

    internal static string IndexInstruction(WordIndexEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!ValidLevels(entry.Levels) || !ValidIdentifier(entry.Identifier) ||
            entry.CrossReference is { } see && (!ValidLabel(see) || entry.PageRangeBookmark is not null))
            throw new ArgumentException("请输入有效的索引层级、类型和交叉引用。", nameof(entry));
        string levels = string.Join(':', entry.Levels.Select(level => level.Trim().Replace(":", @"\:", StringComparison.Ordinal)));
        return $" XE {Quote(levels)}{Range(entry.PageRangeBookmark)}" +
            (entry.Identifier.Equals("I", StringComparison.OrdinalIgnoreCase) ? "" : $@" \f {Quote(entry.Identifier)}") +
            (entry.CrossReference is { } cross ? $@" \t {Quote(cross.Trim())}" : "") + " ";
    }

    internal static string CitationInstruction(WordAuthorityCitation entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!ValidLabel(entry.ShortCitation) || entry.FullCitation is { } full && !ValidLabel(full) ||
            entry.Category is < 1 or > 16)
            throw new ArgumentException("请输入有效的简称、引文和类别。", nameof(entry));
        return $@" TA \s {Quote(entry.ShortCitation.Trim())}" +
            (entry.FullCitation is { } title ? $@" \l {Quote(title.Trim())}" : "") +
            (entry.Category is { } group ? FormattableString.Invariant($@" \c {group}") : "") + Range(entry.PageRangeBookmark) + " ";
    }

    private static ImmutableArray<string> Levels(string text)
    {
        var levels = ImmutableArray.CreateBuilder<string>();
        var level = new StringBuilder();
        for (int index = 0; index < text.Length; index++)
        {
            char current = text[index];
            if (current == '\\' && index + 1 < text.Length && text[index + 1] == ':') level.Append(text[++index]);
            else if (current == ':')
            {
                levels.Add(level.ToString().Trim());
                level.Clear();
                if (levels.Count == 8) return [];
            }
            else level.Append(current);
        }
        levels.Add(level.ToString().Trim());
        return levels.ToImmutable();
    }

    private static string Range(string? bookmark)
    {
        if (bookmark is null) return "";
        if (!TextNavigation.IsBookmarkName(bookmark)) throw new ArgumentException("页码范围需要有效的书签名称。", nameof(bookmark));
        return $@" \r {bookmark}";
    }

    private static bool ValidLevels(ImmutableArray<string> levels) =>
        !levels.IsDefault && levels.Length is > 0 and <= 8 && levels.All(ValidLabel);
    private static bool ValidLabel(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && !value.Any(char.IsControl);
    private static bool ValidIdentifier(string? value) => value is { Length: 1 } && char.IsAsciiLetter(value[0]);
    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
