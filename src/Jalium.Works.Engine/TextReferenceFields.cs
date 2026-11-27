using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class TextReferenceFields
{
    internal static List<string>? Words(TextFieldDefinition definition)
    {
        if (!definition.Arguments.IsEmpty) return null;
        var words = new List<string>();
        string code = definition.Code;
        int index = 0;
        while (index < code.Length)
        {
            if (char.IsWhiteSpace(code[index])) { index++; continue; }
            bool quoted = code[index] == '"';
            int start = quoted ? ++index : index;
            while (index < code.Length && (quoted ? code[index] != '"' : !char.IsWhiteSpace(code[index]))) index++;
            if (quoted && (index == code.Length || index + 1 < code.Length && !char.IsWhiteSpace(code[index + 1]))) return null;
            words.Add(code[start..index]);
            if (quoted) index++;
        }

        for (int word = words.Count - 2; word >= 1; word--)
            if (words[word] == @"\*" && (words[word + 1].Equals("MERGEFORMAT", StringComparison.OrdinalIgnoreCase) ||
                words[word + 1].Equals("CHARFORMAT", StringComparison.OrdinalIgnoreCase)))
                words.RemoveRange(word, 2);
        return words;
    }

    internal static (string Name, bool Page, bool Link)? Read(IReadOnlyList<string> words)
    {
        if (words.Count is not (2 or 3) || !TextNavigation.IsBookmarkName(words[1])) return null;
        string type = words[0].ToUpperInvariant();
        if (type is not ("REF" or "PAGEREF") || words.Count == 3 && !words[2].Equals(@"\h", StringComparison.OrdinalIgnoreCase))
            return null;
        return (words[1], type == "PAGEREF", words.Count == 3);
    }

    internal static Guid LinkId(Guid field) => StableIds.From(field.ToString("N"), "word-reference");

    internal static TextParagraph WithoutExportedLinks(TextParagraph paragraph)
    {
        if (paragraph.Links.IsEmpty || paragraph.Fields.IsEmpty) return paragraph;
        var generated = paragraph.Fields.Where(field => LinkTarget(field) is not null).Select(field => LinkId(field.Id)).ToHashSet();
        return generated.Count == 0 ? paragraph : paragraph with
        {
            Links = [.. paragraph.Links.Where(link => !generated.Contains(link.Id))]
        };
    }

    // The native REF/PAGEREF \h switch defines the link. Project it for Works layout and editor hit testing.
    internal static TextDocument WithLinks(TextDocument document)
    {
        var bookmarks = document.Paragraphs.Concat(document.Tables.SelectMany(table => table.Rows)
            .SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs))
            .SelectMany(paragraph => paragraph.Bookmarks).Select(bookmark => bookmark.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (bookmarks.Count == 0) return document;
        return document with
        {
            Paragraphs = [.. document.Paragraphs.Select(Project)],
            Tables = [.. document.Tables.Select(table => table with
            {
                Rows = [.. table.Rows.Select(row => row with
                {
                    Cells = [.. row.Cells.Select(cell => cell with { Paragraphs = [.. cell.Paragraphs.Select(Project)] })]
                })]
            })]
        };

        TextParagraph Project(TextParagraph paragraph)
        {
            if (paragraph.Fields.IsEmpty || paragraph.Links.Length >= TextNavigation.MaximumPerParagraph) return paragraph;
            ImmutableArray<ParagraphLink>.Builder? links = null;
            foreach (var field in paragraph.Fields)
            {
                int end = field.Start + field.Length;
                if (field.Length == 0 || LinkTarget(field) is not { } target || !bookmarks.Contains(target) ||
                    paragraph.Links.Any(link => link.Start < end && link.Start + link.Length > field.Start))
                    continue;
                links ??= paragraph.Links.ToBuilder();
                links.Add(new(LinkId(field.Id), field.Start, field.Length, TextLinkKind.Bookmark, target));
                if (links.Count == TextNavigation.MaximumPerParagraph) break;
            }
            return links is null ? paragraph : paragraph with { Links = [.. links.OrderBy(link => link.Start)] };
        }
    }

    private static string? LinkTarget(TextField field) =>
        Words(field.Definition) is { } words && Read(words) is { Link: true } reference ? reference.Name : null;
}
