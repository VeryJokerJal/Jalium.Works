using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Lists native XE and TA marks in document order for a particular revision.</summary>
    public static ImmutableArray<WordDirectoryMark> GetDirectoryMarks(WorksSession session, long? revision = null) =>
        DirectoryMarks(GetDocument(session, revision));

    /// <summary>Creates or updates a hidden native XE field at the specified UTF-16 position.</summary>
    public static EditResult SetIndexEntry(WorksSession session, TextRangePoint position, WordIndexEntry entry,
        Guid? markId = null, long? expectedRevision = null) =>
        ApplyDirectoryMark(session, position, WordDirectoryCode.IndexInstruction(entry), entry.PageRangeBookmark,
            markId, expectedRevision);

    /// <summary>Creates or updates a hidden native TA field. A short citation can refer to an existing long citation.</summary>
    public static EditResult SetAuthorityCitation(WorksSession session, TextRangePoint position, WordAuthorityCitation citation,
        Guid? markId = null, long? expectedRevision = null) =>
        ApplyDirectoryMark(session, position, WordDirectoryCode.CitationInstruction(citation), citation.PageRangeBookmark,
            markId, expectedRevision);

    /// <summary>Removes a directory mark without deleting the cited document text.</summary>
    public static EditResult RemoveDirectoryMark(WorksSession session, Guid markId, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("目录标记仅适用于文字文档。", nameof(session));
        var mark = DirectoryMarks(document).FirstOrDefault(mark => mark.Id == markId)
            ?? throw new ArgumentException("找不到指定的目录标记。", nameof(markId));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.directory",
            [PrepareDirectoryMark(document, mark.Position, null, null, mark.Id)]));
    }

    /// <summary>Inserts a paginated native INDEX or TOA field after a body paragraph and calculates its result.</summary>
    public static async Task<WordFieldUpdate> InsertDirectoryAsync(WorksSession session, WordDirectoryKind kind,
        Guid afterParagraphId, int? category = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var source = session.GetSnapshot();
        var prepared = InsertDirectory(source, kind, afterParagraphId, category);
        var result = await RecalculateFieldsAsync(prepared.Snapshot, DateTimeOffset.Now, cancellationToken).ConfigureAwait(false);
        return CommitFields(session, source, result, cancellationToken);
    }

    internal static ImmutableArray<string> AuthorityCategories { get; } =
        ["案例", "法规", "其他权威来源", "规则", "专著", "条例", "宪法",
            "类别 8", "类别 9", "类别 10", "类别 11", "类别 12", "类别 13", "类别 14", "类别 15", "类别 16"];

    internal static ImmutableArray<WordDirectoryMark> DirectoryMarks(TextDocument document) =>
        [.. ParagraphsInReadingOrder(document).SelectMany(paragraph => paragraph.Fields.Select(field =>
            WordDirectoryCode.ReadMark(paragraph, field))).OfType<WordDirectoryMark>()];

    internal static ReplaceParagraphs PrepareDirectoryMark(TextDocument document, TextRangePoint position, string? instruction,
        string? rangeBookmark, Guid? markId)
    {
        if (document.TrackTextRevisions)
            throw new InvalidOperationException("请先关闭修订记录，再编辑目录标记。");
        if (instruction is { Length: > TextFields.MaximumCodeLength })
            throw new ArgumentException("目录标记文字超出域代码长度。", nameof(instruction));
        if (rangeBookmark is not null && !TextNavigation.Bookmarks(document)
            .Any(bookmark => bookmark.Name.Equals(rangeBookmark, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"找不到页码范围书签「{rangeBookmark}」。");
        var paragraph = ParagraphsInReadingOrder(document).FirstOrDefault(item => item.Id == position.ParagraphId)
            ?? throw new ArgumentException("找不到目录标记的段落。", nameof(position));
        int offset = position.Offset;
        if (!TextComments.ValidRange(paragraph.Text, offset, 0) ||
            paragraph.Fields.Any(field => field.Start < offset && offset < field.Start + field.Length))
            throw new ArgumentException("请在现有域之外选择目录标记位置。", nameof(position));

        var fields = paragraph.Fields;
        if (markId is { } existing)
        {
            var old = fields.FirstOrDefault(field => field.Id == existing && WordDirectoryCode.ReadMark(paragraph, field) is not null)
                ?? throw new ArgumentException("指定的标记位于其他段落或已被移除。", nameof(markId));
            if (old.Definition.Locked) throw new InvalidOperationException("此目录标记已锁定。");
            fields = fields.Remove(old);
        }
        if (instruction is not null)
        {
            var field = new TextField(markId ?? Guid.NewGuid(), offset, 0, new(instruction, HasResult: false));
            fields = [.. fields.Add(field).OrderBy(item => item.Start).ThenBy(item => item.Length)];
        }

        var updated = paragraph with { Fields = fields };
        var next = TextNavigation.RewriteParagraphs(document, item => item.Id == updated.Id ? updated : item);
        return new(next.Paragraphs, next.Tables, UseSuppliedPictures: true, UseSuppliedFields: true, UseSuppliedNavigation: true);
    }

    internal static StructureEdit InsertDirectory(DocumentSnapshot source, WordDirectoryKind kind, Guid afterParagraphId, int? category = null)
    {
        if (source.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持插入索引和引文表。", nameof(source));
        if (!Enum.IsDefined(kind) || category is < 1 or > 16 || kind == WordDirectoryKind.Index && category is not null)
            throw new ArgumentException("请选择有效的目录类型和引文类别。", nameof(kind));
        if (document.TrackTextRevisions) throw new InvalidOperationException("请先关闭修订记录，再插入目录。");
        int index = DocumentValidation.IndexOf(document.Paragraphs, paragraph => paragraph.Id == afterParagraphId);
        var marks = DirectoryMarks(document);
        var instructions = kind == WordDirectoryKind.Index
            ? marks.Any(mark => mark.IndexEntry?.Identifier.Equals("I", StringComparison.OrdinalIgnoreCase) == true) ? [" INDEX "]
                : Array.Empty<string>()
            : DirectoryAuthorityCategories(marks).Where(group => category is null || category == group)
                .Select(group => FormattableString.Invariant($@" TOA \h \c {group} \f ")).ToArray();
        if (instructions.Length == 0) throw new InvalidOperationException("请先在正文添加对应的目录标记。");
        var inserted = instructions.Select(instruction => TextParagraph.Create() with
        {
            Fields = [new TextField(Guid.NewGuid(), 0, 0, new(instruction, Dirty: true))]
        }).ToImmutableArray();
        var next = document with { Paragraphs = document.Paragraphs.InsertRange(index + 1, inserted) };
        return new(source with { Document = next }, inserted[0].Id);
    }

    internal static async Task<(DocumentEdit? Edit, Guid? FocusParagraph, int Changed)> PrepareDirectoryCommandAsync(
        DocumentSnapshot source, WordDirectoryKind kind, Guid afterParagraphId, CancellationToken token)
    {
        var prepared = InsertDirectory(source, kind, afterParagraphId);
        var result = await RecalculateFieldsAsync(prepared.Snapshot, DateTimeOffset.Now, token).ConfigureAwait(false);
        var (edit, changed) = FieldEdit(source, result, token);
        return (edit, prepared.FocusParagraph, changed);
    }

    private static EditResult ApplyDirectoryMark(WorksSession session, TextRangePoint position, string instruction,
        string? bookmark, Guid? markId, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("目录标记仅适用于文字文档。", nameof(session));
        var edit = PrepareDirectoryMark(document, position, instruction, bookmark, markId);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.directory", [edit]));
    }

    private static IEnumerable<int> DirectoryAuthorityCategories(ImmutableArray<WordDirectoryMark> marks)
    {
        var citations = marks.Select(mark => mark.Citation).OfType<WordAuthorityCitation>().ToArray();
        var defined = DefinedCitationCategories(citations);
        return citations.Select(citation => CitationCategory(citation, defined)).Distinct().Order();
    }

    private static Dictionary<string, int> DefinedCitationCategories(IEnumerable<WordAuthorityCitation> citations) =>
        citations.Where(citation => citation.FullCitation is not null)
            .GroupBy(citation => citation.ShortCitation, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(citation => citation.Category ?? 1).Distinct()
                .Take(2).ToArray() is [int one] ? one : 1, StringComparer.OrdinalIgnoreCase);

    private static int CitationCategory(WordAuthorityCitation citation, IReadOnlyDictionary<string, int> categories) =>
        citation.Category ?? (citation.FullCitation is null ? categories.GetValueOrDefault(citation.ShortCitation, 1) : 1);
}
