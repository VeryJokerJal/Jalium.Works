using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordFieldInfo(Guid ParagraphId, TextField Field, string CachedResult)
{
    public TextRangePoint? ResultEnd { get; init; }
}

public sealed record WordFieldUpdate(long SourceRevision, long Revision, int ChangedFields);

public static partial class WordSdk
{
    /// <summary>Returns visible fields with separate code and cached result, including nested result fields.</summary>
    public static ImmutableArray<WordFieldInfo> GetFields(WorksSession session, long? revision = null)
    {
        var document = GetDocument(session, revision);
        var spanning = document.FieldSpans.ToLookup(span => span.Start.ParagraphId);
        var results = ImmutableArray.CreateBuilder<WordFieldInfo>();
        foreach (var paragraph in ParagraphsInReadingOrder(document))
        {
            string text = paragraph.Text;
            foreach (var span in spanning[paragraph.Id])
            {
                var field = SpanField(span, paragraph);
                string cached = TextNavigation.BookmarkText(document, new(span.Id, "", span.Start, span.End),
                    DocumentValidation.MaximumParagraphCharacters);
                results.Add(new(paragraph.Id, field, cached) { ResultEnd = span.End });
            }
            foreach (var field in VisibleFields(paragraph.Fields))
                results.Add(new(paragraph.Id, field, text.Substring(field.Start, field.Length)));
        }
        return results.ToImmutable();
    }

    private static TextField SpanField(TextFieldSpan span, TextParagraph paragraph) =>
        new(span.Id, span.Start.Offset, paragraph.Text.Length - span.Start.Offset, span.Definition);

    /// <summary>Recalculates supported unlocked fields and publishes their caches as one edit.</summary>
    public static async Task<WordFieldUpdate> UpdateFieldsAsync(WorksSession session, DateTimeOffset? calculationTime = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var source = session.GetSnapshot();
        var result = await RecalculateFieldsAsync(source, calculationTime ?? DateTimeOffset.Now, cancellationToken).ConfigureAwait(false);
        return CommitFields(session, source, result, cancellationToken);
    }

    /// <summary>Inserts and calculates a native TOC field with live heading and custom TC entry links.</summary>
    public static Task<WordFieldUpdate> InsertTableOfContentsAsync(WorksSession session, string title = "目录",
        CancellationToken cancellationToken = default) =>
        InsertTableOfContentsAsync(session, new WordTableOfContentsOptions(title), cancellationToken);

    /// <summary>Inserts a native TOC with a bookmark scope, paragraph style levels or selected TC entries.</summary>
    public static async Task<WordFieldUpdate> InsertTableOfContentsAsync(WorksSession session, WordTableOfContentsOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        var source = session.GetSnapshot();
        var result = await RecalculateFieldsAsync(InsertContents(source, options), DateTimeOffset.Now, cancellationToken).ConfigureAwait(false);
        return CommitFields(session, source, result, cancellationToken);
    }

    private static DocumentSnapshot InsertContents(DocumentSnapshot source, WordTableOfContentsOptions options)
    {
        if (source.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持目录。", nameof(source));
        var definition = new TextFieldDefinition(WordContentsRule.Author(document, options), Dirty: true);
        var parsed = WordFieldCode.Parse(definition) ?? throw new ArgumentException("目录域代码无效。", nameof(options));
        var paragraphs = ParagraphsInReadingOrder(document).ToArray();
        ImmutableArray<WordOutlineEntry> outline = default;
        if (SelectContents(document, parsed, ParagraphOrder(paragraphs), ReferenceTargets(document, paragraphs), ref outline).Entries.IsEmpty)
            throw new InvalidOperationException("所选范围中没有符合条件的标题、段落样式或目录项域。");
        var opening = TextParagraph.Create();
        var closing = TextParagraph.Create();
        var toc = new TextFieldSpan(Guid.NewGuid(), new(opening.Id, 0), new(closing.Id, 0), definition);
        var inserted = document with
        {
            Paragraphs = [TextParagraph.Create(options.Title, ParagraphRole.Title), opening, closing, .. document.Paragraphs],
            FieldSpans = [toc, .. document.FieldSpans],
            Tables = [.. document.Tables.Select(table => table.ParentCellId is null && table.AfterParagraphId is null
                ? table with { AfterParagraphId = closing.Id } : table)]
        };
        return source with { Document = inserted };
    }

    internal static async Task<(DocumentEdit? Edit, int Changed)> PrepareFieldCommandAsync(DocumentSnapshot source,
        WordTableOfContentsOptions? contents, CancellationToken token)
    {
        var result = await RecalculateFieldsAsync(contents is not null ? InsertContents(source, contents) : source,
            DateTimeOffset.Now, token).ConfigureAwait(false);
        return FieldEdit(source, result, token);
    }

    private static (DocumentEdit? Edit, int Changed) FieldEdit(DocumentSnapshot source, FieldCalculation result, CancellationToken token)
    {
        var tableFields = new HashSet<Guid>();
        TextTableFormulaCalculation.Refresh(result.Document, token, tableFields);
        DocumentEdit? edit = ReferenceEquals(source.Document, result.Document)
            ? tableFields.Count == 0 ? null : new RefreshTextTableFormulas()
            : new ReplaceParagraphs(result.Document.Paragraphs, result.Document.Tables, UseSuppliedPictures: true,
                UseSuppliedFields: true, UseSuppliedNavigation: true) { FieldSpans = result.Document.FieldSpans };
        return (edit, result.ChangedFields + tableFields.Count);
    }

    private static WordFieldUpdate CommitFields(WorksSession session, DocumentSnapshot source, FieldCalculation result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (edit, changed) = FieldEdit(source, result, token);
        if (edit is null) return new(source.Revision, source.Revision, 0);
        var receipt = session.ApplyCommands(new ApplyRequest(session.DocumentId, source.Revision, Guid.NewGuid(), "word.fields",
            [edit]));
        return new(source.Revision, receipt.Revision, changed);
    }

    private static async Task<FieldCalculation> RecalculateFieldsAsync(DocumentSnapshot source, DateTimeOffset time, CancellationToken token,
        bool referencesOnly = false, bool bibliographyOnly = false)
    {
        if (source.Document is not TextDocument current)
            throw new ArgumentException("仅文字文档支持域更新。", nameof(source));
        var changed = new HashSet<Guid>();
        for (int pass = 0; pass < 8; pass++)
        {
            token.ThrowIfCancellationRequested();
            if (!bibliographyOnly)
            {
                current = RefreshCaptionBookmarks(current);
                current = TextHeadingReferences.Refresh(current, token, changed);
            }
            var paragraphs = ParagraphsInReadingOrder(current).ToArray();
            var spanning = current.FieldSpans.ToLookup(span => span.Start.ParagraphId);
            var generated = current.FieldSpans.IsEmpty ? null : SpanningFieldSlices(current);
            var candidates = paragraphs.SelectMany(paragraph =>
                paragraph.Fields.Select(field => (Paragraph: paragraph, Field: field, Span: (TextFieldSpan?)null))
                    .Concat(spanning[paragraph.Id].Select(span => (Paragraph: paragraph, Field: SpanField(span, paragraph), Span: (TextFieldSpan?)span))))
                .Where(item => !item.Field.Definition.Locked)
                .Select(item => (item.Paragraph, item.Field, item.Span, Code: WordFieldCode.Parse(item.Field.Definition)))
                .Where(item => item.Code is { Kind: not WordFieldKind.ContentsMark } code &&
                    (!bibliographyOnly || code.Kind is WordFieldKind.Citation or WordFieldKind.Bibliography) &&
                    (!referencesOnly || code.Kind is WordFieldKind.Sequence or WordFieldKind.Reference or WordFieldKind.PageReference or WordFieldKind.NumberReference) &&
                    !(code.Kind is WordFieldKind.Reference or WordFieldKind.NumberReference && TextHeadingReferences.IsHeadingBookmark(code.Target!)) &&
                    (item.Span is not null || !TextFields.OverlapsInlineObject(item.Paragraph, item.Field) &&
                        generated?[item.Paragraph.Id].Any(slice => TextFieldSpans.ContainsResult(item.Field, slice.Start, slice.End)) != true)).ToArray();
            if (candidates.Length == 0) return new(current, changed.Count);
            var order = ParagraphOrder(paragraphs);
            var bookmarks = ReferenceTargets(current, paragraphs);
            var sequences = ResolveSequences(paragraphs, current.Styles);
            ImmutableDictionary<Guid, TextListMarker>? numbering = null;
            var contents = new Dictionary<Guid, ContentsSelection>();
            ImmutableArray<WordOutlineEntry> outline = default;
            var requested = new HashSet<WordLayoutAnchor>();
            bool paginate = false;
            var anchored = current;
            DirectoryLayout? directory = null;
            WordBibliographyLayout? bibliography = null;
            foreach (var (paragraph, field, span, parsed) in candidates)
            {
                var code = parsed!;
                switch (code.Kind)
                {
                    case WordFieldKind.Page:
                        requested.Add(new(paragraph.Id, field.Start));
                        paginate = true;
                        break;
                    case WordFieldKind.PageCount: paginate = true; break;
                    case WordFieldKind.PageReference when bookmarks.TryGetValue(code.Target!, out var mark):
                        requested.Add(new(mark.paragraph.Id, mark.bookmark.Start));
                        paginate = true;
                        break;
                    case WordFieldKind.Contents:
                        var selection = SelectContents(current, code, order, bookmarks, ref outline);
                        foreach (var entry in selection.Entries) requested.Add(new(entry.ParagraphId, entry.Offset));
                        if ((code.Hyperlinks || span is not null) && !selection.Entries.IsEmpty)
                        {
                            (var document, var names) = MakeContentsAnchors(anchored, selection.Entries, code.ContentsRule?.Bookmark);
                            anchored = document;
                            selection = selection with { Names = names };
                        }
                        contents.Add(field.Id, selection);
                        paginate |= !selection.Entries.IsEmpty;
                        break;
                    case WordFieldKind.Directory:
                        if (directory is null)
                        {
                            directory = new(current, paragraphs, token);
                            anchored = directory.Locate(anchored, requested);
                        }
                        paginate |= requested.Count > 0;
                        break;
                }
            }
            var layout = paginate ? await DocumentOutput.LocateWordAnchorsAsync(source with { Document = anchored }, requested, token)
                .ConfigureAwait(false) : null;
            var edits = new Dictionary<Guid, List<(Guid Field, CachedValue Value)>>();
            var spans = new List<(TextFieldSpan Field, CachedValue Value)>();
            foreach (var (paragraph, field, span, parsed) in candidates)
            {
                var code = parsed!;
                CachedValue? value = code.Kind switch
                {
                    WordFieldKind.Page when layout!.Locations.TryGetValue(new(paragraph.Id, field.Start), out var page) => Number(page.PageLabel),
                    WordFieldKind.PageCount => Number(layout!.PageCount),
                    WordFieldKind.PageReference when bookmarks.TryGetValue(code.Target!, out var mark) &&
                        layout!.Locations.TryGetValue(new(mark.paragraph.Id, mark.bookmark.Start), out var target) =>
                        ReferenceCache(paragraph, field, code, target.PageLabel.ToString(CultureInfo.InvariantCulture)),
                    WordFieldKind.Reference when bookmarks.TryGetValue(code.Target!, out var mark) => ReferenceCache(paragraph, field, code,
                        IsRecursive(paragraph, field, mark, order) ? null : mark.bookmark.End is null
                            ? mark.paragraph.Text.Substring(mark.bookmark.Start, mark.bookmark.Length)
                            : TextNavigation.BookmarkText(current, TextNavigation.Range(mark.paragraph, mark.bookmark),
                                DocumentValidation.MaximumParagraphCharacters + 1),
                        recursive: true),
                    WordFieldKind.NumberReference when bookmarks.TryGetValue(code.Target!, out var mark) => ReferenceCache(paragraph, field, code,
                        TextReferenceFields.ParagraphNumber(numbering ??= TextNumbering.Resolve(current), mark.paragraph.Id)),
                    WordFieldKind.Reference or WordFieldKind.PageReference or WordFieldKind.NumberReference when !bookmarks.ContainsKey(code.Target!) =>
                        ReferenceCache(paragraph, field, code, null),
                    WordFieldKind.Sequence when sequences.TryGetValue(field.Id, out var number) => new(number, []),
                    WordFieldKind.Date => new(time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), []),
                    WordFieldKind.Time => new(time.ToString("HH:mm", CultureInfo.InvariantCulture), []),
                    WordFieldKind.Contents => MakeContentsCache(field, contents[field.Id], layout, pageLinks: span is not null && !code.Hyperlinks),
                    WordFieldKind.Directory => directory!.Cache(field, code.Directory!, layout),
                    WordFieldKind.Citation => (bibliography ??= new(WordBibliographyStore.Read(current), paragraphs)).Citation(code.Citation!) is { } citation
                        ? new(citation, []) : null,
                    WordFieldKind.Bibliography => (bibliography ??= new(WordBibliographyStore.Read(current), paragraphs)).Bibliography(code.Bibliography!) is { } rows
                        ? new(string.Join('\n', rows.Select(row => row.Text)), [], ReplaceLinks: true) { BibliographyRows = rows } : null,
                    _ => null
                };
                if (value is null) continue;
                if (span is not null)
                {
                    spans.Add((span, value));
                    continue;
                }
                if (!edits.TryGetValue(paragraph.Id, out var fields)) edits.Add(paragraph.Id, fields = []);
                fields.Add((field.Id, value));
            }

            bool updated = false;
            var changes = new Dictionary<Guid, List<TextCacheChange>>();
            var updatedBody = anchored.Paragraphs.Select(Update).ToImmutableArray();
            var updatedTables = anchored.Tables.Select(table => table with
            {
                Rows = [.. table.Rows.Select(row => row with
                {
                    Cells = [.. row.Cells.Select(cell => cell with { Paragraphs = [.. cell.Paragraphs.Select(Update)] })]
                })]
            }).ToImmutableArray();
            var next = anchored;
            if (updated)
            {
                next = TextNavigation.RemapBookmarks(anchored, anchored with { Paragraphs = updatedBody, Tables = updatedTables }, changes);
                next = TextFieldSpans.Remap(anchored, next, changes);
            }
            for (int item = spans.Count - 1; item >= 0; item--)
            {
                token.ThrowIfCancellationRequested();
                var (original, cache) = spans[item];
                if (next.FieldSpans.FirstOrDefault(span => span.Id == original.Id) is not { } remapped) continue;
                var revised = ReplaceSpanningCache(next, remapped, cache);
                if (ReferenceEquals(revised, next)) continue;
                changed.Add(remapped.Id);
                next = revised;
            }
            if (ReferenceEquals(current, next)) return new(current, changed.Count);
            current = next;

            TextParagraph Update(TextParagraph paragraph)
            {
                if (!edits.TryGetValue(paragraph.Id, out var replacements)) return paragraph;
                foreach (var (id, value) in Enumerable.Reverse(replacements))
                {
                    var field = paragraph.Fields.Single(item => item.Id == id);
                    var next = TextFields.ApplyCache(paragraph, field, value.Text, value.Links, value.ReplaceLinks, value.ReferenceLink);
                    if (!value.BibliographyRows.IsDefault)
                    {
                        int offset = field.Start;
                        foreach (var row in value.BibliographyRows)
                        {
                            next = FormatBibliographyRow(next, offset, row);
                            offset += row.Text.Length + 1;
                        }
                    }
                    if (!ReferenceEquals(next, paragraph))
                    {
                        changed.Add(id);
                        updated = true;
                        if (!paragraph.Text.AsSpan(field.Start, field.Length).SequenceEqual(value.Text))
                        {
                            if (!changes.TryGetValue(paragraph.Id, out var ranges)) changes.Add(paragraph.Id, ranges = []);
                            ranges.Add(new(field.Start, field.Length, value.Text.Length));
                        }
                    }
                    paragraph = next;
                }
                return paragraph;
            }
        }
        throw new InvalidOperationException("域结果的重新分页无法稳定，文档未被修改。");

        static CachedValue Number(int value) => new(value.ToString(CultureInfo.InvariantCulture), []);
    }

    private sealed record ContentsSelection(ImmutableArray<WordOutlineEntry> Entries, string[]? Names = null, string? Status = null);

    private static ContentsSelection SelectContents(TextDocument document, WordFieldCode code, Dictionary<Guid, int> order,
        Dictionary<string, (TextParagraph paragraph, ParagraphBookmark bookmark)> bookmarks, ref ImmutableArray<WordOutlineEntry> outline)
    {
        TextBookmarkRange? scope = null;
        var rule = code.ContentsRule;
        if (rule?.Bookmark is { } scopeName)
        {
            if (!bookmarks.TryGetValue(scopeName, out var target)) return new([], Status: "错误!未定义书签。");
            scope = TextNavigation.Range(target.paragraph, target.bookmark);
        }

        IEnumerable<WordOutlineEntry> headings;
        if (rule?.Styles.IsEmpty == false)
        {
            var sheet = document.Styles ?? TextStyleResolver.BuiltIn;
            var levelsById = sheet.ParagraphStyles.Where(style => rule.Styles.ContainsKey(style.Name))
                .ToDictionary(style => style.Id, style => rule.Styles[style.Name], StringComparer.Ordinal);
            var styles = new TextStyleResolver(sheet);
            headings = OutlineEntries(document, paragraph =>
            {
                if (styles.StyleFor(paragraph) is { } id && levelsById.TryGetValue(id, out int level)) return level;
                int heading = HeadingLevel(paragraph, styles);
                return InHeadingLevels(heading) ? heading : 0;
            });
        }
        else
        {
            if (outline.IsDefault) outline = OutlineEntries(document);
            headings = outline.Where(entry => entry.Kind != WordOutlineEntryKind.Heading || InHeadingLevels(entry.Level));
        }

        var selectedParagraphs = scope is { TableColumns: not null }
            ? TextNavigation.TableBookmarkParagraphs(document, scope).Select(paragraph => paragraph.Id).ToHashSet() : null;
        var entries = headings.Where(entry =>
            InScope(entry) &&
            (entry.Kind == WordOutlineEntryKind.Heading || code.IncludeMarks && entry.Kind == WordOutlineEntryKind.ContentsMark &&
                entry.Level >= (rule?.FirstEntryLevel ?? 1) && entry.Level <= (rule?.LastEntryLevel ?? 9) &&
                (code.MarkType is null || string.Equals(entry.ContentsType ?? "C", code.MarkType, StringComparison.OrdinalIgnoreCase))))
            .ToImmutableArray();
        return new(entries, Status: entries.IsEmpty && scope is not null ? "未找到目录项。" : null);

        bool InScope(WordOutlineEntry entry) => selectedParagraphs is not null
            ? selectedParagraphs.Contains(entry.ParagraphId)
            : scope is null || Compare(entry, scope.Start) >= 0 && Compare(entry, scope.End) < 0;

        bool InHeadingLevels(int level) => code.IncludeHeadings && level >= code.FirstLevel && level <= code.LastLevel;

        int Compare(WordOutlineEntry entry, TextRangePoint limit)
        {
            int paragraph = order[entry.ParagraphId].CompareTo(order[limit.ParagraphId]);
            return paragraph == 0 ? entry.Offset.CompareTo(limit.Offset) : paragraph;
        }
    }

    private static CachedValue? MakeContentsCache(TextField field, ContentsSelection contents, WordAnchorLayout? layout, bool pageLinks = false)
    {
        if (contents.Status is { } status) return new(status, [], ReplaceLinks: true);
        if (contents.Entries.IsEmpty) return new("", [], ReplaceLinks: true);
        var output = new StringBuilder();
        var links = ImmutableArray.CreateBuilder<ParagraphLink>();
        for (int index = 0; index < contents.Entries.Length; index++)
        {
            var entry = contents.Entries[index];
            if (!layout!.Locations.TryGetValue(new(entry.ParagraphId, entry.Offset), out var page)) return null;
            if (index > 0) output.Append('\n');
            output.Append('\u2002', (entry.Level - 1) * 2);
            int start = output.Length;
            output.Append(entry.Title);
            output.Append('\t');
            int pageStart = output.Length;
            string label = page.PageLabel.ToString(CultureInfo.InvariantCulture);
            output.Append(label);
            if (contents.Names is { } names)
                links.Add(new(ContentsLinkId(field.Id, entry.Id), pageLinks ? pageStart : start,
                    pageLinks ? label.Length : entry.Title.Length, TextLinkKind.Bookmark, names[index]));
        }
        return new(output.ToString(), links.ToImmutable(), ReplaceLinks: true);
    }

    private static Guid ContentsLinkId(Guid field, Guid entry)
    {
        Span<byte> input = stackalloc byte[32], hash = stackalloc byte[32];
        field.TryWriteBytes(input);
        entry.TryWriteBytes(input[16..]);
        SHA256.HashData(input, hash);
        return new Guid(hash[..16]);
    }

    private static IEnumerable<TextField> VisibleFields(ImmutableArray<TextField> fields)
    {
        foreach (var field in fields)
        {
            yield return field;
            foreach (var child in VisibleFields(field.ResultFields)) yield return child;
        }
    }

    private sealed record FieldCalculation(TextDocument Document, int ChangedFields);
    private sealed record CachedValue(string Text, ImmutableArray<ParagraphLink> Links, bool ReplaceLinks = false, bool ReferenceLink = false)
    {
        internal ImmutableArray<WordBibliographyRow> BibliographyRows { get; init; }
    }
}
