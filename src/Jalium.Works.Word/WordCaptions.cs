using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordCaptionObjectKind { Figure, Table }
public enum WordCrossReferenceKind { LabelAndNumber, FullCaption, Page }

public sealed record WordCaptionObject(Guid Id, WordCaptionObjectKind Kind, Guid? ParagraphId, string Name);

public sealed record WordCaptionInfo(Guid Id, Guid ParagraphId, Guid? ObjectId, string Sequence,
    string LabelAndNumber, string Text);

public sealed record WordReferenceIssue(Guid ParagraphId, Guid FieldId, int Start, int Length, string Target, string Message);

public static partial class WordSdk
{
    private const string CaptionBookmark = "_JwCap", LabelBookmark = "_JwNum", ImportedCaptionBookmark = "_JwRef", ImportedLabelBookmark = "_JwSeq";
    private const string MissingReference = "错误！未找到引用源。";
    private const string CircularReference = "错误！交叉引用包含自身。";

    public static ImmutableArray<WordCaptionObject> GetCaptionObjects(WorksSession session, long? revision = null) =>
        CaptionObjects(GetDocument(session, revision));

    public static ImmutableArray<WordCaptionInfo> GetCaptions(WorksSession session, long? revision = null) =>
        Captions(GetDocument(session, revision));

    /// <summary>Finds missing or self-referencing native fields at their source locations, even before caches are updated.</summary>
    public static ImmutableArray<WordReferenceIssue> GetReferenceIssues(WorksSession session, long? revision = null) =>
        ReferenceIssues(GetDocument(session, revision));

    /// <summary>Creates a native Caption paragraph, with an independent SEQ series for images or tables.</summary>
    public static Task<WordFieldUpdate> InsertCaptionAsync(WorksSession session, Guid objectId, string text,
        CancellationToken cancellationToken = default) =>
        RunStructureEditAsync(session, source => InsertCaption(source, objectId, text), cancellationToken);

    /// <summary>Inserts a linked native REF or PAGEREF field at a UTF-16 offset in the specified paragraph.</summary>
    public static Task<WordFieldUpdate> InsertCrossReferenceAsync(WorksSession session, Guid paragraphId, int offset,
        Guid captionId, WordCrossReferenceKind kind, CancellationToken cancellationToken = default) =>
        RunStructureEditAsync(session, source => InsertReference(source, paragraphId, offset, captionId, kind), cancellationToken);

    /// <summary>Moves a captioned table or image after the specified body paragraph and recalculates the references.</summary>
    public static Task<WordFieldUpdate> MoveCaptionedObjectAsync(WorksSession session, Guid captionId, Guid afterParagraphId,
        CancellationToken cancellationToken = default) =>
        RunStructureEditAsync(session, source => MoveCaption(source, captionId, afterParagraphId), cancellationToken);

    /// <summary>Removes the caption and its bookmark targets while preserving the object.</summary>
    public static Task<WordFieldUpdate> DeleteCaptionAsync(WorksSession session, Guid captionId,
        CancellationToken cancellationToken = default) =>
        RunStructureEditAsync(session, source => RemoveCaption(source, captionId), cancellationToken);

    private static async Task<WordFieldUpdate> RunStructureEditAsync(WorksSession session,
        Func<DocumentSnapshot, StructureEdit> prepare, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session);
        token.ThrowIfCancellationRequested();
        var snapshot = session.GetSnapshot();
        var draft = prepare(snapshot);
        if (ReferenceEquals(draft.Snapshot.Document, snapshot.Document)) return new(snapshot.Revision, snapshot.Revision, 0);
        var result = await RecalculateFieldsAsync(draft.Snapshot, DateTimeOffset.Now, token, referencesOnly: true).ConfigureAwait(false);
        return CommitFields(session, snapshot, result, token);
    }

    internal sealed record StructureEdit(DocumentSnapshot Snapshot, Guid? FocusParagraph);

    internal static async Task<(DocumentEdit? Edit, Guid? FocusParagraph, int Changed)> PrepareStructureEditAsync(
        DocumentSnapshot source, Func<DocumentSnapshot, StructureEdit> prepare, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var draft = prepare(source);
        if (ReferenceEquals(draft.Snapshot.Document, source.Document)) return (null, draft.FocusParagraph, 0);
        var result = await RecalculateFieldsAsync(draft.Snapshot, DateTimeOffset.Now, token, referencesOnly: true).ConfigureAwait(false);
        var (edit, changed) = FieldEdit(source, result, token);
        return (edit, draft.FocusParagraph, changed);
    }

    internal static ImmutableArray<WordCaptionObject> CaptionObjects(TextDocument document)
    {
        int figures = 0, tables = 0;
        var tableGroups = document.Tables.Where(table => table.ParentCellId is null).ToLookup(table => table.AfterParagraphId);
        var result = ImmutableArray.CreateBuilder<WordCaptionObject>();
        AddTables(null);
        foreach (var paragraph in document.Paragraphs)
        {
            foreach (var run in paragraph.Runs)
                if (run.Picture is { } picture)
                {
                    string name = $"图片 {++figures}";
                    if (!string.IsNullOrWhiteSpace(picture.AlternateText)) name += $" · {Short(picture.AlternateText)}";
                    result.Add(new(picture.Id, WordCaptionObjectKind.Figure, paragraph.Id, name));
                }
            AddTables(paragraph.Id);
        }
        return result.ToImmutable();

        void AddTables(Guid? anchor)
        {
            foreach (var table in tableGroups[anchor])
                result.Add(new(table.Id, WordCaptionObjectKind.Table, anchor, $"表格 {++tables} · {table.Rows.Length} 行 × {table.ColumnWidths.Length} 列"));
        }
    }

    internal static ImmutableArray<WordCaptionInfo> Captions(TextDocument document)
    {
        var result = ImmutableArray.CreateBuilder<WordCaptionInfo>();
        foreach (var paragraph in document.Paragraphs)
        {
            if (paragraph.Role != ParagraphRole.Caption || CaptionField(paragraph) is not { } pair) continue;
            Guid? objectId = paragraph.Bookmarks.Select(bookmark => AttachmentId(bookmark.Name)).FirstOrDefault(id => id.HasValue);
            string text = paragraph.Text;
            result.Add(new(pair.Field.Id, paragraph.Id, objectId, pair.Code.Target!, text[..(pair.Field.Start + pair.Field.Length)], text));
        }
        return result.ToImmutable();
    }

    internal static ImmutableArray<WordReferenceIssue> ReferenceIssues(TextDocument document)
    {
        var paragraphs = ParagraphsInReadingOrder(document).ToArray();
        var targets = ReferenceTargets(document, paragraphs);
        var issues = ImmutableArray.CreateBuilder<WordReferenceIssue>();
        foreach (var paragraph in paragraphs)
        foreach (var field in paragraph.Fields)
        {
            if (WordFieldCode.Parse(field.Definition) is not { Kind: WordFieldKind.Reference or WordFieldKind.PageReference } code) continue;
            string? error = targets.TryGetValue(code.Target!, out var target)
                ? code.Kind == WordFieldKind.Reference && IsRecursive(paragraph, field, target) ? CircularReference : null
                : MissingReference;
            if (error is not null) issues.Add(new(paragraph.Id, field.Id, field.Start, field.Length, code.Target!, error));
        }
        return issues.ToImmutable();
    }

    internal static StructureEdit InsertCaption(DocumentSnapshot source, Guid objectId, string text)
    {
        var document = CaptionDocument(source);
        ArgumentNullException.ThrowIfNull(text);
        text = text.Trim();
        if (text.Length > 2048 || text.Any(char.IsControl)) throw new ArgumentException("题注需在同一行且至多 2048 个字符。", nameof(text));
        XmlConvert.VerifyXmlChars(text);
        var objects = CaptionObjects(document);
        var item = objects.FirstOrDefault(item => item.Id == objectId)
            ?? throw new InvalidOperationException("找不到所选的正文图片或表格。");
        if (Captions(document).Any(other => other.ObjectId == objectId))
            throw new InvalidOperationException("此对象已经有题注。");
        string label = item.Kind == WordCaptionObjectKind.Figure ? "图 " : "表 ";
        string sequence = item.Kind == WordCaptionObjectKind.Figure ? "Figure" : "Table";
        string line = label + "1" + (text.Length == 0 ? "" : "  " + text);
        var caption = TextParagraph.Create(line, ParagraphRole.Caption) with
        {
            Fields = [new(Guid.NewGuid(), label.Length, 1, new($" SEQ {sequence} \\* ARABIC ", Dirty: true))],
            Bookmarks =
            [
                new(Guid.NewGuid(), BookmarkName(CaptionBookmark, objectId), 0, line.Length),
                new(Guid.NewGuid(), BookmarkName(LabelBookmark, objectId), 0, label.Length + 1)
            ]
        };
        document = item.Kind == WordCaptionObjectKind.Table ? PlaceBeforeTable(document, item.Id, caption) :
            PlaceAfterFigure(document, item, caption, objects);
        return new(source with { Document = document }, caption.Id);
    }

    internal static StructureEdit InsertReference(DocumentSnapshot source, Guid paragraphId, int offset,
        Guid captionId, WordCrossReferenceKind kind)
    {
        var document = CaptionDocument(source);
        var caption = FindCaption(document, captionId);
        var paragraphs = document.Paragraphs;
        int targetIndex = IndexOf(paragraphs, caption.ParagraphId);
        int insertionIndex = IndexOf(paragraphs, paragraphId);
        var anchor = paragraphs[targetIndex];
        var insertion = paragraphs[insertionIndex];
        if (insertion.Id == anchor.Id)
            throw new InvalidOperationException("请在题注所在段落以外插入交叉引用。");
        if (offset < 0 || offset > insertion.Text.Length || !TextNavigation.Boundary(insertion.Text, offset))
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (insertion.Fields.Any(field => field.Start < offset && offset < field.Start + field.Length) ||
            insertion.Links.Any(link => link.Start < offset && offset < link.Start + link.Length))
            throw new InvalidOperationException("请将插入点移到现有域或链接之外。");
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (caption.ObjectId is { } owner && !CaptionObjects(document).Any(candidate => candidate.Id == owner))
            throw new InvalidOperationException("题注原对象已删除。");

        bool label = kind == WordCrossReferenceKind.LabelAndNumber;
        int length = label ? caption.LabelAndNumber.Length : caption.Text.Length;
        string bookmarkName = caption.ObjectId is { } attached
            ? BookmarkName(label ? LabelBookmark : CaptionBookmark, attached)
            : BookmarkName(label ? ImportedLabelBookmark : ImportedCaptionBookmark, caption.Id);
        if (!anchor.Bookmarks.Any(bookmark => bookmark.Name.Equals(bookmarkName, StringComparison.OrdinalIgnoreCase)))
            paragraphs = paragraphs.SetItem(targetIndex, anchor with { Bookmarks = anchor.Bookmarks.Add(new(Guid.NewGuid(), bookmarkName, 0, length)) });
        insertion = TextNavigation.ReplaceRunsAt(insertion, TextFields.ReplaceRuns(insertion, offset, offset, "…"), offset, offset, 1, preserveFields: true);
        string fieldType = kind == WordCrossReferenceKind.Page ? "PAGEREF" : "REF";
        var field = new TextField(Guid.NewGuid(), offset, 1, new($" {fieldType} {bookmarkName} \\h ", Dirty: true));
        paragraphs = paragraphs.SetItem(insertionIndex, insertion with { Fields = [.. insertion.Fields.Add(field).OrderBy(item => item.Start)] });
        return new(source with { Document = document with { Paragraphs = paragraphs } }, null);
    }

    internal static StructureEdit MoveCaption(DocumentSnapshot source, Guid captionId, Guid afterParagraphId)
    {
        var document = CaptionDocument(source);
        var caption = FindCaption(document, captionId);
        if (caption.ObjectId is not { } owner || CaptionObjects(document).FirstOrDefault(item => item.Id == owner) is not { } item)
            throw new InvalidOperationException("该题注没有可移动的图片或表格。");
        if (document.Paragraphs[IndexOf(document.Paragraphs, afterParagraphId)].Role == ParagraphRole.Caption)
            throw new InvalidOperationException("请将光标移到非题注的目标正文段落。");
        int oldIndex = IndexOf(document.Paragraphs, caption.ParagraphId);
        var paragraph = document.Paragraphs[oldIndex];
        document = DetachCaption(document, oldIndex, movingTableId: item.Kind == WordCaptionObjectKind.Table ? item.Id : null);
        int newIndex = IndexOf(document.Paragraphs, afterParagraphId);
        if (item.Kind == WordCaptionObjectKind.Table)
        {
            var tables = document.Tables.Select(table => table.Id == item.Id ? table with { AfterParagraphId = paragraph.Id } : table);
            document = document with { Paragraphs = document.Paragraphs.Insert(newIndex + 1, paragraph), Tables = [.. tables] };
        }
        else
        {
            int oldAnchor = IndexOf(document.Paragraphs, item.ParagraphId!.Value);
            if (oldAnchor != newIndex)
            {
                var old = document.Paragraphs[oldAnchor];
                var run = old.Runs.First(run => run.Picture?.Id == item.Id);
                if (run.Picture?.Anchor?.Locked == true) throw new InvalidOperationException("图片锚点已锁定。");
                var reduced = old.Runs.Remove(run);
                var target = document.Paragraphs[newIndex];
                document = document with
                {
                    Paragraphs = document.Paragraphs.SetItem(oldAnchor, old with { Runs = reduced.IsEmpty ? [new TextRun("")] : reduced })
                        .SetItem(newIndex, target with { Runs = target.Runs.Add(run) })
                };
            }
            document = PlaceAfterFigure(document, item with { ParagraphId = afterParagraphId }, paragraph, CaptionObjects(document));
        }
        return new(source with { Document = TextSections.AfterBodyEdit(document, document.Paragraphs) }, paragraph.Id);
    }

    internal static StructureEdit RemoveCaption(DocumentSnapshot source, Guid captionId)
    {
        var document = CaptionDocument(source);
        var caption = FindCaption(document, captionId);
        var detached = DetachCaption(document, IndexOf(document.Paragraphs, caption.ParagraphId));
        return new(source with { Document = TextSections.AfterBodyEdit(detached, detached.Paragraphs) }, null);
    }

    private static TextDocument DetachCaption(TextDocument document, int index, Guid? movingTableId = null)
    {
        var paragraphs = document.Paragraphs;
        var removing = paragraphs[index].Id;
        Guid? fallback = index == 0 ? null : paragraphs[index - 1].Id;
        var tables = document.Tables.Select(table => table.AfterParagraphId == removing && table.Id != movingTableId
            ? table with { AfterParagraphId = fallback } : table);
        var remaining = paragraphs.RemoveAt(index);
        return document with { Paragraphs = remaining.IsEmpty ? [TextParagraph.Create()] : remaining, Tables = [.. tables] };
    }

    private static TextDocument PlaceBeforeTable(TextDocument document, Guid tableId, TextParagraph caption)
    {
        var tables = document.Tables;
        int tableIndex = DocumentValidation.IndexOf(tables, table => table.Id == tableId);
        Guid? anchor = tables[tableIndex].AfterParagraphId;
        int index = anchor is { } host ? IndexOf(document.Paragraphs, host) + 1 : 0;
        var shifted = tables.Select((table, ordinal) => ordinal >= tableIndex && table.AfterParagraphId == anchor
            ? table with { AfterParagraphId = caption.Id } : table);
        return document with { Paragraphs = document.Paragraphs.Insert(index, caption), Tables = [.. shifted] };
    }

    private static TextDocument PlaceAfterFigure(TextDocument document, WordCaptionObject item, TextParagraph caption,
        ImmutableArray<WordCaptionObject> objects)
    {
        int index = IndexOf(document.Paragraphs, item.ParagraphId!.Value) + 1;
        var earlier = objects.TakeWhile(candidate => candidate.Id != item.Id)
            .Where(candidate => candidate.Kind == WordCaptionObjectKind.Figure && candidate.ParagraphId == item.ParagraphId)
            .Select(candidate => candidate.Id).ToHashSet();
        while (index < document.Paragraphs.Length && document.Paragraphs[index] is { Role: ParagraphRole.Caption } sibling &&
               sibling.Bookmarks.Any(bookmark => AttachmentId(bookmark.Name) is { } owner && earlier.Contains(owner)))
            index++;
        return document with { Paragraphs = document.Paragraphs.Insert(index, caption) };
    }

    private static int IndexOf(ImmutableArray<TextParagraph> paragraphs, Guid id) =>
        DocumentValidation.IndexOf(paragraphs, paragraph => paragraph.Id == id);

    private static TextDocument CaptionDocument(DocumentSnapshot source) =>
        source.Document as TextDocument ?? throw new ArgumentException("仅文字文档支持题注和交叉引用。", nameof(source));

    private static WordCaptionInfo FindCaption(TextDocument document, Guid id) => Captions(document).FirstOrDefault(caption => caption.Id == id)
        ?? throw new InvalidOperationException("找不到所选题注。");

    private static (TextField Field, WordFieldCode Code)? CaptionField(TextParagraph paragraph)
    {
        foreach (var field in paragraph.Fields)
            if (WordFieldCode.Parse(field.Definition) is { Kind: WordFieldKind.Sequence } code)
                return (field, code);
        return null;
    }

    private static Guid? AttachmentId(string name) => name.Length == 38 &&
        (name.StartsWith(CaptionBookmark, StringComparison.OrdinalIgnoreCase) || name.StartsWith(LabelBookmark, StringComparison.OrdinalIgnoreCase)) &&
        Guid.TryParseExact(name.AsSpan(6), "N", out var id) ? id : null;

    private static string BookmarkName(string prefix, Guid id) => $"{prefix}{id:N}";

    private static TextDocument RefreshCaptionBookmarks(TextDocument document)
    {
        ImmutableArray<TextParagraph>.Builder? updated = null;
        for (int index = 0; index < document.Paragraphs.Length; index++)
        {
            var paragraph = document.Paragraphs[index];
            if (paragraph.Role != ParagraphRole.Caption || paragraph.Bookmarks.IsEmpty || CaptionField(paragraph) is not { } pair)
                continue;
            int textLength = paragraph.Text.Length;
            int labelLength = pair.Field.Start + pair.Field.Length;
            var bookmarks = paragraph.Bookmarks.Select(bookmark => bookmark.Name switch
            {
                var name when AttachmentId(name) is not null && name.StartsWith(CaptionBookmark, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(BookmarkName(ImportedCaptionBookmark, pair.Field.Id), StringComparison.OrdinalIgnoreCase) =>
                    bookmark with { Start = 0, Length = textLength },
                var name when AttachmentId(name) is not null && name.StartsWith(LabelBookmark, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(BookmarkName(ImportedLabelBookmark, pair.Field.Id), StringComparison.OrdinalIgnoreCase) =>
                    bookmark with { Start = 0, Length = labelLength },
                _ => bookmark
            }).ToImmutableArray();
            if (paragraph.Bookmarks.SequenceEqual(bookmarks)) continue;
            updated ??= document.Paragraphs.ToBuilder();
            updated[index] = paragraph with { Bookmarks = bookmarks };
        }
        return updated is null ? document : document with { Paragraphs = updated.ToImmutable() };
    }

    private static string Short(string text)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length > 56 ? text[..(char.IsHighSurrogate(text[55]) ? 55 : 56)] + "…" : text;
    }

    private static Dictionary<string, (TextParagraph paragraph, ParagraphBookmark bookmark)> ReferenceTargets(
        TextDocument document, IEnumerable<TextParagraph> paragraphs)
    {
        var targets = new Dictionary<string, (TextParagraph, ParagraphBookmark)>(StringComparer.OrdinalIgnoreCase);
        HashSet<Guid>? attachedObjects = null;
        foreach (var paragraph in paragraphs)
        foreach (var bookmark in paragraph.Bookmarks)
        {
            if (paragraph.Role == ParagraphRole.Caption && AttachmentId(bookmark.Name) is { } attached)
            {
                attachedObjects ??= CaptionObjects(document).Select(item => item.Id).ToHashSet();
                if (!attachedObjects.Contains(attached)) continue;
            }
            targets.Add(bookmark.Name, (paragraph, bookmark));
        }
        return targets;
    }

    private static bool IsRecursive(TextParagraph paragraph, TextField field, (TextParagraph paragraph, ParagraphBookmark bookmark) target)
        => target.paragraph.Id == paragraph.Id && field.Start < target.bookmark.Start + target.bookmark.Length &&
           field.Start + field.Length > target.bookmark.Start;

    private static CachedValue ReferenceCache(TextParagraph paragraph, TextField field, WordFieldCode code, string? text,
        bool recursive = false)
    {
        if (text is null) return new(recursive ? CircularReference : MissingReference, [], ReferenceLink: true);
        Guid linkId = TextReferenceFields.LinkId(field.Id);
        bool conflict = paragraph.Links.Any(link => link.Id != linkId && link.Start < field.Start + field.Length &&
            link.Start + link.Length > field.Start);
        var links = code.Hyperlinks && text.Length > 0 && !conflict
            ? ImmutableArray.Create(new ParagraphLink(linkId, 0, text.Length, TextLinkKind.Bookmark, code.Target!)) : [];
        return new(text, links, ReferenceLink: true);
    }

    private static Dictionary<Guid, string> ResolveSequences(IEnumerable<TextParagraph> paragraphs, TextStyleSheet? sheet)
    {
        var results = new Dictionary<Guid, string>();
        var numbers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var restarts = new Dictionary<(string, int), int>();
        var headings = new int[10];
        var styles = new TextStyleResolver(sheet);
        foreach (var paragraph in paragraphs)
        {
            int level = HeadingLevel(paragraph, styles);
            if (level > 0) headings[level]++;
            foreach (var field in paragraph.Fields)
            {
                if (WordFieldCode.Parse(field.Definition) is not { Kind: WordFieldKind.Sequence } code ||
                    TextFields.OverlapsInlineObject(paragraph, field)) continue;
                string name = code.Target!.ToUpperInvariant();
                int number = numbers.GetValueOrDefault(name);
                if (code.RestartHeading is > 0 and var restart)
                {
                    var key = (name, restart);
                    if (restarts.GetValueOrDefault(key) != headings[restart]) number = 0;
                    restarts[key] = headings[restart];
                }
                if (!code.RepeatNumber) numbers[name] = number = code.ResetNumber ?? number + 1;
                results.Add(field.Id, code.RepeatNumber && number == 0 && !numbers.ContainsKey(name)
                    ? "错误！没有前一个编号。" : TextNumbering.Format(number, code.NumberFormat));
            }
        }
        return results;
    }
}
