namespace Jalium.Works.Engine;

internal sealed class TextParagraphNumbering(TextDocument document, TextListDefinitions definitions)
{
    private readonly TextStyleResolver _styles = new(document.Styles);
    private readonly Dictionary<string, TextParagraphStyle> _paragraphs =
        document.Styles?.ParagraphStyles.ToDictionary(style => style.Id, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextListAssignment?> _resolved = new(StringComparer.Ordinal);

    internal static TextDocument Refresh(TextDocument? previous, TextDocument current, TextListDefinitions? definitions = null,
        CancellationToken cancellationToken = default)
    {
        if (previous is not null && current.Paragraphs == previous.Paragraphs && current.Tables == previous.Tables &&
            current.Styles == previous.Styles && current.ListStyles == previous.ListStyles && current.Lists == previous.Lists &&
            current.NumberingStyles == previous.NumberingStyles)
            return current;
        if (!HasBindings(current) && (previous is null || !HasBindings(previous))) return current;
        var numbering = new TextParagraphNumbering(current, definitions ?? new(current));
        return TextNavigation.RewriteParagraphs(current, paragraph =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (paragraph.SuppressStyleNumbering || paragraph.Numbering is { FromParagraphStyle: false }) return paragraph;
            var inherited = numbering.ForParagraph(paragraph);
            if (inherited is not null && paragraph.Numbering is { } previousAssignment)
                inherited = inherited with { TextIndent = previousAssignment.TextIndent, HangingIndent = previousAssignment.HangingIndent };
            return inherited == paragraph.Numbering ? paragraph : paragraph with { Numbering = inherited };
        });

        static bool HasBindings(TextDocument value) => value.Styles?.ParagraphStyles.Any(style => style.NumberingListId.HasValue) == true;
    }

    private TextListAssignment? ForParagraph(TextParagraph paragraph)
    {
        if (_styles.StyleFor(paragraph) is not { } id) return null;
        if (!_resolved.TryGetValue(id, out var assignment))
        {
            assignment = ForStyle(id);
            _resolved.Add(id, assignment);
        }
        return assignment is null ? null : assignment with { ParagraphStyleId = paragraph.StyleId };
    }

    private TextListAssignment? ForStyle(string id)
    {
        var lineage = new List<string>();
        Guid? listId = null;
        for (string? name = id; name is not null && _paragraphs.TryGetValue(name, out var style); name = style.BasedOn)
        {
            lineage.Add(name);
            listId ??= style.NumberingListId;
        }
        if (listId is not { } list || definitions.ForList(list) is not { } levels) return null;
        int level = StyleLevel(levels, lineage);
        return levels[level] is null ? null : new(list, level) { FromParagraphStyle = true };
    }

    internal static int StyleLevel(TextListLevel?[] levels, IEnumerable<string> lineage)
    {
        foreach (var name in lineage)
        {
            int index = Array.FindIndex(levels, level => level?.ParagraphStyleId == name);
            if (index >= 0) return index;
        }
        return 0;
    }
}
