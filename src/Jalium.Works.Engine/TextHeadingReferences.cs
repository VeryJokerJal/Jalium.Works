using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class TextHeadingReferences
{
    private const string Prefix = "_JwHead";
    private const string TooLong = "错误！引用结果超出段落容量。";

    internal static string BookmarkName(Guid paragraph) => $"{Prefix}{paragraph:N}";

    internal static bool IsHeadingBookmark(string name) => name.Length == Prefix.Length + 32 &&
        name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _);

    internal static bool HasLiveField(TextParagraph paragraph) => paragraph.Fields.Any(field => Read(field) is not null);

    internal static TextDocument Refresh(TextDocument document, CancellationToken token = default, ISet<Guid>? changedFields = null)
    {
        if (document.EditingProtection?.IsActive == true) return document;
        var entries = new Dictionary<Guid, (TextParagraph Paragraph, (TextField Field, TextReference Reference)[] Fields)>();
        var revisions = document.Revisions.ToLookup(revision => revision.ParagraphId);
        foreach (var paragraph in TextComments.Paragraphs(document))
        {
            token.ThrowIfCancellationRequested();
            if (paragraph.Fields.IsEmpty) continue;
            var references = paragraph.Fields.Select(field => (Field: field, Reference: Read(field)))
                .Where(item => item.Reference.HasValue && !TextFields.OverlapsInlineObject(paragraph, item.Field) &&
                    !revisions[paragraph.Id].Any(revision => revision.Start < item.Field.Start + item.Field.Length &&
                        revision.Start + revision.Length > item.Field.Start))
                .Select(item => (item.Field, item.Reference!.Value)).ToArray();
            if (references.Length > 0) entries.Add(paragraph.Id, (paragraph, references));
        }
        if (entries.Count == 0) return document;

        var targets = new Dictionary<string, TextParagraph>(StringComparer.OrdinalIgnoreCase);
        foreach (var paragraph in TextComments.Paragraphs(document))
            foreach (var mark in paragraph.Bookmarks)
                if (IsHeadingBookmark(mark.Name)) targets.Add(mark.Name, paragraph);
        ImmutableDictionary<Guid, TextListMarker>? numbering = null;
        var projections = new Dictionary<Guid, (TextParagraph Paragraph, bool Circular)>();
        var changes = new Dictionary<Guid, List<TextCacheChange>>();
        var evaluating = new HashSet<Guid>();
        foreach (var entry in entries.Values) Project(entry.Paragraph);
        if (!projections.Any(item => !ReferenceEquals(item.Value.Paragraph, entries[item.Key].Paragraph))) return document;
        var updated = document with
        {
            Paragraphs = Map(document.Paragraphs, Replace),
            Tables = Map(document.Tables, table =>
            {
                var rows = Map(table.Rows, row =>
                {
                    var cells = Map(row.Cells, cell =>
                    {
                        var paragraphs = Map(cell.Paragraphs, Replace);
                        return paragraphs == cell.Paragraphs ? cell : cell with { Paragraphs = paragraphs };
                    });
                    return cells == row.Cells ? row : row with { Cells = cells };
                });
                return rows == table.Rows ? table : table with { Rows = rows };
            })
        };
        return TextFieldCacheAnchors.Rebase(document, updated, changes);

        TextParagraph Replace(TextParagraph paragraph) => projections.TryGetValue(paragraph.Id, out var computed) ? computed.Paragraph : paragraph;

        (TextParagraph Paragraph, bool Circular) Project(TextParagraph original)
        {
            if (!entries.TryGetValue(original.Id, out var input)) return (original, false);
            if (projections.TryGetValue(original.Id, out var computed)) return computed;
            if (evaluating.Count >= 96 || !evaluating.Add(original.Id)) return (original, true);
            try
            {
                token.ThrowIfCancellationRequested();
                bool circular = false;
                var paragraph = original;
                for (int index = input.Fields.Length - 1; index >= 0; index--)
                {
                    var (field, reference) = input.Fields[index];
                    string result;
                    bool exists = targets.TryGetValue(reference.Name, out var target);
                    bool linked = exists && reference.Link;
                    if (!exists) result = TextReferenceFields.Missing;
                    else if (reference.Kind == TextReferenceKind.Page) continue;
                    else if (reference.Kind == TextReferenceKind.Number)
                        result = TextReferenceFields.ParagraphNumber(numbering ??= TextNumbering.Resolve(document), target!.Id);
                    else
                    {
                        var source = Project(target!);
                        circular |= source.Circular;
                        linked &= !source.Circular;
                        result = source.Circular ? TextReferenceFields.Circular : source.Paragraph.Text;
                    }
                    int available = DocumentValidation.MaximumParagraphCharacters - paragraph.Text.Length + field.Length;
                    if (result.Length > available)
                    {
                        if (TooLong.Length > available) continue;
                        result = TooLong;
                        linked = false;
                    }
                    var links = TextReferenceFields.ResultLinks(paragraph, field, reference.Name, result, linked);
                    var next = TextFields.ApplyCache(paragraph, field, result, links, referenceLink: true);
                    if (ReferenceEquals(next, paragraph)) continue;
                    if (result.Length != field.Length || !paragraph.Text.AsSpan(field.Start, field.Length).SequenceEqual(result))
                    {
                        if (!changes.TryGetValue(paragraph.Id, out var ranges)) changes.Add(paragraph.Id, ranges = []);
                        ranges.Add(new(field.Start, field.Length, result.Length));
                    }
                    changedFields?.Add(field.Id);
                    paragraph = next;
                }
                return projections[original.Id] = (paragraph, circular);
            }
            finally { evaluating.Remove(original.Id); }
        }
    }

    private static TextReference? Read(TextField field)
    {
        if (field.Definition.Locked || !field.ResultFields.IsEmpty ||
            !field.Definition.Code.Contains(Prefix, StringComparison.OrdinalIgnoreCase)) return null;
        return TextReferenceFields.Words(field.Definition) is { } words && TextReferenceFields.Read(words) is { } reference &&
            IsHeadingBookmark(reference.Name) ? reference : null;
    }

    private static ImmutableArray<T> Map<T>(ImmutableArray<T> original, Func<T, T> replace) where T : class
    {
        ImmutableArray<T>.Builder? updated = null;
        for (int index = 0; index < original.Length; index++)
        {
            var item = replace(original[index]);
            if (!ReferenceEquals(item, original[index])) (updated ??= original.ToBuilder())[index] = item;
        }
        return updated?.MoveToImmutable() ?? original;
    }
}
