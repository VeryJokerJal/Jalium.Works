using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordFieldInfo(Guid ParagraphId, TextField Field, string CachedResult);

public sealed record WordFieldUpdate(long SourceRevision, long Revision, int ChangedFields);

public static partial class WordSdk
{
    /// <summary>Returns visible fields with separate code and cached result, including nested result fields.</summary>
    public static ImmutableArray<WordFieldInfo> GetFields(WorksSession session, long? revision = null) =>
        [.. ParagraphsInReadingOrder(GetDocument(session, revision)).SelectMany(paragraph =>
        {
            string text = paragraph.Text;
            return VisibleFields(paragraph.Fields).Select(field => new WordFieldInfo(paragraph.Id, field, text.Substring(field.Start, field.Length)));
        })];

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
    public static async Task<WordFieldUpdate> InsertTableOfContentsAsync(WorksSession session, string title = "目录",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(title) || title.Any(char.IsControl))
            throw new ArgumentException("目录标题应填写在同一行。", nameof(title));
        var source = session.GetSnapshot();
        var result = await RecalculateFieldsAsync(InsertContents(source, title), DateTimeOffset.Now, cancellationToken).ConfigureAwait(false);
        return CommitFields(session, source, result, cancellationToken);
    }

    private static DocumentSnapshot InsertContents(DocumentSnapshot source, string title)
    {
        if (source.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持目录。", nameof(source));
        if (OutlineEntries(document).All(entry => entry.Kind == WordOutlineEntryKind.Bookmark))
            throw new InvalidOperationException("文档尚无标题或目录项域。");
        var toc = TextParagraph.Create() with
        {
            Fields = [new TextField(Guid.NewGuid(), 0, 0, new TextFieldDefinition(" TOC \\o \"1-9\" \\h \\f ", Dirty: true))]
        };
        var inserted = document with
        {
            Paragraphs = [TextParagraph.Create(title, ParagraphRole.Title), toc, .. document.Paragraphs],
            Tables = [.. document.Tables.Select(table => table.ParentCellId is null && table.AfterParagraphId is null
                ? table with { AfterParagraphId = toc.Id } : table)]
        };
        return source with { Document = inserted };
    }

    internal static async Task<(ReplaceParagraphs? Edit, int Changed)> PrepareFieldCommandAsync(DocumentSnapshot source, bool insert,
        CancellationToken token)
    {
        var result = await RecalculateFieldsAsync(insert ? InsertContents(source, "目录") : source,
            DateTimeOffset.Now, token).ConfigureAwait(false);
        return (FieldEdit(source, result), result.ChangedFields);
    }

    private static ReplaceParagraphs? FieldEdit(DocumentSnapshot source, FieldCalculation result) =>
        ReferenceEquals(source.Document, result.Document) ? null :
        new ReplaceParagraphs(result.Document.Paragraphs, result.Document.Tables, UseSuppliedPictures: true, UseSuppliedFields: true,
            UseSuppliedNavigation: true);

    private static WordFieldUpdate CommitFields(WorksSession session, DocumentSnapshot source, FieldCalculation result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (FieldEdit(source, result) is not { } edit) return new(source.Revision, source.Revision, 0);
        var receipt = session.ApplyCommands(new ApplyRequest(session.DocumentId, source.Revision, Guid.NewGuid(), "word.fields",
            [edit]));
        return new(source.Revision, receipt.Revision, result.ChangedFields);
    }

    private static async Task<FieldCalculation> RecalculateFieldsAsync(DocumentSnapshot source, DateTimeOffset time, CancellationToken token,
        bool referencesOnly = false)
    {
        if (source.Document is not TextDocument current)
            throw new ArgumentException("仅文字文档支持域更新。", nameof(source));
        var changed = new HashSet<Guid>();
        for (int pass = 0; pass < 8; pass++)
        {
            token.ThrowIfCancellationRequested();
            current = RefreshCaptionBookmarks(current);
            var paragraphs = ParagraphsInReadingOrder(current).ToArray();
            var candidates = paragraphs.SelectMany(paragraph => paragraph.Fields.Where(field => !field.Definition.Locked)
                .Select(field => (Paragraph: paragraph, Field: field, Code: WordFieldCode.Parse(field.Definition))))
                .Where(item => item.Code is { Kind: not WordFieldKind.ContentsMark } code &&
                    (!referencesOnly || code.Kind is WordFieldKind.Sequence or WordFieldKind.Reference or WordFieldKind.PageReference) &&
                    !ContainsPicture(item.Paragraph, item.Field)).ToArray();
            if (candidates.Length == 0) return new(current, changed.Count);
            var bookmarks = ReferenceTargets(current, paragraphs);
            var sequences = ResolveSequences(paragraphs, current.Styles);
            var contents = new Dictionary<Guid, (ImmutableArray<WordOutlineEntry> Entries, string[]? Names)>();
            ImmutableArray<WordOutlineEntry> outline = default;
            var requested = new HashSet<WordLayoutAnchor>();
            bool paginate = false;
            var anchored = current;
            foreach (var (paragraph, field, parsed) in candidates)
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
                        if (outline.IsDefault) outline = OutlineEntries(current);
                        var entries = outline.Where(entry => IncludesContentsEntry(code, entry)).ToImmutableArray();
                        foreach (var entry in entries) requested.Add(new(entry.ParagraphId, entry.Offset));
                        string[]? names = null;
                        if (code.Hyperlinks) (anchored, names) = MakeContentsAnchors(anchored, entries);
                        contents.Add(field.Id, (entries, names));
                        paginate |= entries.Length > 0;
                        break;
                }
            }
            var layout = paginate ? await DocumentOutput.LocateWordAnchorsAsync(source with { Document = anchored }, requested, token)
                .ConfigureAwait(false) : null;
            var edits = new Dictionary<Guid, List<(Guid Field, CachedValue Value)>>();
            foreach (var (paragraph, field, parsed) in candidates)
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
                        IsRecursive(paragraph, field, mark) ? null : mark.paragraph.Text.Substring(mark.bookmark.Start, mark.bookmark.Length),
                        recursive: true),
                    WordFieldKind.Reference or WordFieldKind.PageReference when !bookmarks.ContainsKey(code.Target!) =>
                        ReferenceCache(paragraph, field, code, null),
                    WordFieldKind.Sequence when sequences.TryGetValue(field.Id, out var number) => new(number, []),
                    WordFieldKind.Date => new(time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), []),
                    WordFieldKind.Time => new(time.ToString("HH:mm", CultureInfo.InvariantCulture), []),
                    WordFieldKind.Contents => MakeContentsCache(field, contents[field.Id], layout),
                    _ => null
                };
                if (value is null) continue;
                if (!edits.TryGetValue(paragraph.Id, out var fields)) edits.Add(paragraph.Id, fields = []);
                fields.Add((field.Id, value));
            }

            bool updated = false;
            var updatedBody = anchored.Paragraphs.Select(Update).ToImmutableArray();
            var updatedTables = anchored.Tables.Select(table => table with
            {
                Rows = [.. table.Rows.Select(row => row with
                {
                    Cells = [.. row.Cells.Select(cell => cell with { Paragraphs = [.. cell.Paragraphs.Select(Update)] })]
                })]
            }).ToImmutableArray();
            if (!updated && ReferenceEquals(current, anchored)) return new(current, changed.Count);
            current = anchored with { Paragraphs = updatedBody, Tables = updatedTables };

            TextParagraph Update(TextParagraph paragraph)
            {
                if (!edits.TryGetValue(paragraph.Id, out var replacements)) return paragraph;
                foreach (var (id, value) in Enumerable.Reverse(replacements))
                {
                    var field = paragraph.Fields.Single(item => item.Id == id);
                    var next = ApplyCache(paragraph, field, value);
                    if (!ReferenceEquals(next, paragraph)) { changed.Add(id); updated = true; }
                    paragraph = next;
                }
                return paragraph;
            }
        }
        throw new InvalidOperationException("域结果的重新分页无法稳定，文档未被修改。");

        static CachedValue Number(int value) => new(value.ToString(CultureInfo.InvariantCulture), []);
    }

    private static bool IncludesContentsEntry(WordFieldCode code, WordOutlineEntry entry) =>
        entry.Level >= code.FirstLevel && entry.Level <= code.LastLevel &&
        (code.IncludeHeadings && entry.Kind == WordOutlineEntryKind.Heading || code.IncludeMarks &&
            entry.Kind == WordOutlineEntryKind.ContentsMark && (code.MarkType is null ||
                string.Equals(entry.ContentsType ?? "C", code.MarkType, StringComparison.OrdinalIgnoreCase)));

    private static CachedValue? MakeContentsCache(TextField field, (ImmutableArray<WordOutlineEntry> Entries, string[]? Names) contents,
        WordAnchorLayout? layout)
    {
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
            if (contents.Names is { } names)
                links.Add(new(ContentsLinkId(field.Id, entry.Id), start, entry.Title.Length, TextLinkKind.Bookmark, names[index]));
            output.Append('\t').Append(page.PageLabel.ToString(CultureInfo.InvariantCulture));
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

    private static TextParagraph ApplyCache(TextParagraph paragraph, TextField field, CachedValue value)
    {
        int start = field.Start, end = start + field.Length;
        var keepLinks = value.ReplaceLinks
            ? paragraph.Links.Where(link => link.Start < start || link.Start + link.Length > end).ToImmutableArray()
            : value.ReferenceLink ? paragraph.Links.RemoveAll(link => link.Id == TextReferenceFields.LinkId(field.Id)) : paragraph.Links;
        var valueLinks = value.Links.Select(link => link with { Start = start + link.Start }).ToImmutableArray();
        bool unchangedText = paragraph.Text.AsSpan(start, field.Length).SequenceEqual(value.Text);
        if (unchangedText && field.Definition.HasResult && !field.Definition.Dirty && field.ResultFields.IsEmpty &&
            paragraph.Links.SequenceEqual(keepLinks.Concat(valueLinks).OrderBy(link => link.Start))) return paragraph;

        var replacement = field with
        {
            Length = value.Text.Length, Definition = field.Definition with { Dirty = false, HasResult = true }, ResultFields = []
        };
        var body = paragraph with { Links = keepLinks };
        if (!unchangedText) body = TextNavigation.ReplaceRunsAt(body, ReplaceRange(paragraph, start, end, value.Text), start, end, value.Text.Length);
        var combined = body.Links.Concat(valueLinks).OrderBy(link => link.Start).ToImmutableArray();
        int index = paragraph.Fields.IndexOf(field);
        int delta = replacement.Length - field.Length;
        return body with
        {
            Fields = [.. paragraph.Fields.Take(index), replacement, .. paragraph.Fields.Skip(index + 1).Select(item => TextFields.Shift(item, delta))],
            Links = combined
        };
    }

    private static ImmutableArray<TextRun> ReplaceRange(TextParagraph paragraph, int start, int end, string value)
    {
        var runs = ImmutableArray.CreateBuilder<TextRun>();
        int offset = 0;
        bool inserted = false;
        foreach (var run in paragraph.Runs)
        {
            if (run.Picture is not null) { runs.Add(run); continue; }
            int next = offset + run.Text.Length;
            if (offset < start) runs.Add(run with { Text = run.Text[..Math.Min(start - offset, run.Text.Length)] });
            if (!inserted && start <= next)
            {
                if (value.Length > 0) runs.Add(new(value, run.Format));
                inserted = true;
            }
            if (next > end) runs.Add(run with { Text = run.Text[Math.Max(0, end - offset)..] });
            offset = next;
        }
        if (!inserted && value.Length > 0) runs.Add(new(value));
        if (runs.Count == 0) runs.Add(new(""));
        return runs.ToImmutable();
    }

    private static bool ContainsPicture(TextParagraph paragraph, TextField field)
    {
        int offset = 0;
        foreach (var run in paragraph.Runs)
        {
            if (run.Picture is not null && offset >= field.Start && offset < field.Start + field.Length) return true;
            offset += run.Text.Length;
        }
        return false;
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
    private sealed record CachedValue(string Text, ImmutableArray<ParagraphLink> Links, bool ReplaceLinks = false, bool ReferenceLink = false);
}
