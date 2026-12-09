using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

/// <summary>Assigns a named paragraph style to a level in a native Word table of contents.</summary>
public sealed record WordContentsStyle(string Name, int Level);

/// <summary>Controls the sources and scope of an automatically updated table of contents.</summary>
public sealed record WordTableOfContentsOptions(string Title = "目录", string? Bookmark = null, bool IncludeHeadings = true,
    int FirstHeadingLevel = 1, int LastHeadingLevel = 9, bool IncludeEntryFields = true, string? EntryFieldType = null)
{
    public ImmutableArray<WordContentsStyle> ParagraphStyles { get; init; } = [];
}

internal sealed record WordContentsRule(string? Bookmark, ImmutableDictionary<string, int> Styles, int FirstEntryLevel = 1, int LastEntryLevel = 9)
{
    internal static bool TryReadStyles(string text, out ImmutableDictionary<string, int> styles)
    {
        foreach (var separator in new[] { CultureInfo.CurrentCulture.TextInfo.ListSeparator, ",", ";" }.Distinct(StringComparer.Ordinal))
        {
            var parts = text.Split(separator, StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || parts.Length % 2 != 0 || parts.Length > TextStyleResolver.MaximumStyles * 2) continue;
            var names = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < parts.Length; index += 2)
            {
                if (!ValidName(parts[index]) || !int.TryParse(parts[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int level) ||
                    level is < 1 or > 9 || !names.TryAdd(parts[index], level)) break;
            }
            if (names.Count * 2 == parts.Length)
            {
                styles = names.ToImmutable();
                return true;
            }
        }
        styles = ImmutableDictionary<string, int>.Empty;
        return false;
    }

    internal static string Author(TextDocument document, WordTableOfContentsOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Title) || options.Title.Any(char.IsControl))
            throw new ArgumentException("目录标题应填写在同一行。", nameof(options));
        if (options.Bookmark is { } scope && (!TextNavigation.IsBookmarkName(scope) ||
            !TextNavigation.Bookmarks(document).Any(bookmark => bookmark.Name.Equals(scope, StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("请选择文档中的目录范围书签。", nameof(options));
        if (options.FirstHeadingLevel is < 1 or > 9 || options.LastHeadingLevel is < 1 or > 9 ||
            options.LastHeadingLevel < options.FirstHeadingLevel || options.ParagraphStyles.IsDefault ||
            options.EntryFieldType is { } type && (!options.IncludeEntryFields || type.Length != 1 || !char.IsAsciiLetter(type[0])) ||
            !options.IncludeHeadings && !options.IncludeEntryFields && options.ParagraphStyles.IsEmpty)
            throw new ArgumentException("请选择有效的目录来源及级别。", nameof(options));
        var instruction = new List<string> { "TOC", @"\h" };
        if (options.IncludeHeadings)
            instruction.Add(FormattableString.Invariant($@"\o ""{options.FirstHeadingLevel}-{options.LastHeadingLevel}"""));
        if (options.IncludeEntryFields)
            instruction.Add(options.EntryFieldType is { } identifier ? @"\f " + identifier : @"\f");
        if (options.Bookmark is { } bookmark)
            instruction.Add(@"\b " + bookmark);
        if (!options.ParagraphStyles.IsEmpty)
        {
            var styles = document.Styles ?? TextStyleResolver.BuiltIn;
            var available = styles.ParagraphStyles.Select(style => style.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var style in options.ParagraphStyles)
                if (style is null || !ValidName(style.Name) || style.Name.IndexOfAny([',', ';', '"']) >= 0 || !available.Contains(style.Name) ||
                    style.Level is < 1 or > 9 || !names.Add(style.Name))
                    throw new ArgumentException("请选择文档中唯一的段落样式及目录级别。", nameof(options));
            string separator = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
            string rules = string.Join(separator, options.ParagraphStyles.SelectMany(style =>
                new[] { style.Name, style.Level.ToString(CultureInfo.InvariantCulture) }));
            instruction.Add("\\t \"" + rules.Replace("\\", "\\\\", StringComparison.Ordinal) + "\"");
        }
        string code = " " + string.Join(' ', instruction) + " ";
        if (code.Length > TextFields.MaximumCodeLength)
            throw new ArgumentException("目录域代码超出长度限制。", nameof(options));
        return code;
    }

    private static bool ValidName(string text) => text is { Length: > 0 and <= 255 } && !text.All(char.IsWhiteSpace) && !text.Any(char.IsControl);
}
