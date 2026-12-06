using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordParagraphStyleInspection(string? StyleId, TextStyleProperties Properties,
    ParagraphAlignment EffectiveAlignment, int? EffectiveOutlineLevel);

public static partial class WordSdk
{
    /// <summary>Returns the native paragraph style definitions, or the built-in styles for an unstyled document.</summary>
    public static TextStyleSheet GetParagraphStyles(WorksSession session, long? revision = null) =>
        StyleDocument(session, revision).Styles ?? TextStyleResolver.BuiltIn;

    /// <summary>Returns a paragraph's inherited appearance and its alignment and outline overrides.</summary>
    public static WordParagraphStyleInspection InspectParagraphStyle(WorksSession session, Guid paragraphId, long? revision = null)
    {
        var document = StyleDocument(session, revision);
        var paragraph = TextProofing.Find(document, paragraphId);
        var resolver = new TextStyleResolver(document.Styles ?? TextStyleResolver.BuiltIn);
        var style = ResolveParagraphStyle(document, paragraph, resolver);
        var marker = TextNumbering.Resolve(document).GetValueOrDefault(paragraph.Id);
        return new(resolver.StyleFor(paragraph), style, TextStyleResolver.Alignment(paragraph, style, marker),
            paragraph.OutlineLevel ?? style.OutlineLevel);
    }

    /// <summary>Resolves the table, paragraph, character, theme and direct formatting of a run in the requested revision.</summary>
    public static TextFormat GetEffectiveRunFormat(WorksSession session, Guid paragraphId, int runIndex, long? revision = null)
    {
        var document = StyleDocument(session, revision);
        var paragraph = TextProofing.Find(document, paragraphId);
        if ((uint)runIndex >= (uint)paragraph.Runs.Length) throw new ArgumentOutOfRangeException(nameof(runIndex));
        var styles = new TextStyleResolver(document.Styles ?? TextStyleResolver.BuiltIn);
        var run = paragraph.Runs[runIndex];
        int offset = 0;
        for (int index = 0; index < runIndex; index++) offset += paragraph.Runs[index].Text.Length;
        var link = paragraph.Links.Any(item => item.Start <= offset && offset < item.Start + item.Length);
        return styles.EffectiveRun(run.Format, ResolveParagraphStyle(document, paragraph, styles), link);
    }

    /// <summary>Creates or updates a style. Descendants are resolved from the new definition.</summary>
    public static EditResult SetParagraphStyle(WorksSession session, TextParagraphStyle style, long? expectedRevision = null) =>
        ApplyStyleEdit(session, new SetTextParagraphStyle(style), expectedRevision);

    /// <summary>Applies a style to a paragraph while retaining direct character and paragraph formatting.</summary>
    public static EditResult ApplyParagraphStyle(WorksSession session, Guid paragraphId, string? styleId, long? expectedRevision = null) =>
        ApplyStyleEdit(session, new SetTextParagraphStyleAssignment(paragraphId, styleId), expectedRevision);

    public static ImmutableArray<TextCharacterStyle> GetCharacterStyles(WorksSession session, long? revision = null) =>
        GetParagraphStyles(session, revision).CharacterStyles;

    public static EditResult SetCharacterStyle(WorksSession session, TextCharacterStyle style, long? expectedRevision = null) =>
        ApplyStyleEdit(session, new SetTextCharacterStyle(style), expectedRevision);

    /// <summary>Assigns a character style to a UTF-16 range in a body or table paragraph, retaining direct formatting.</summary>
    public static EditResult ApplyCharacterStyle(WorksSession session, Guid paragraphId, int start, int length, string? styleId,
        long? expectedRevision = null, string author = "Jalium Works")
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var document = snapshot.Document as TextDocument ?? throw new ArgumentException("样式操作需要正文会话。", nameof(session));
        var edit = CreateCharacterStyleEdit(document, TextProofing.Find(document, paragraphId), start, length, styleId, author);
        if (edit is null && session.GetSnapshot().Revision != snapshot.Revision) throw new EditConflictException("文档版本已变化，请基于当前版本重试。");
        return edit is null ? new EditResult(snapshot.Revision, false, []) : ApplyStyleEdit(session, edit, snapshot.Revision);
    }

    public static TextTheme? GetTheme(WorksSession session, long? revision = null) => StyleDocument(session, revision).Styles?.Theme;

    public static EditResult SetTheme(WorksSession session, TextTheme? theme, long? expectedRevision = null) =>
        ApplyStyleEdit(session, new SetTextTheme(theme), expectedRevision);

    internal static ReviseText? CreateCharacterStyleEdit(TextDocument document, TextParagraph paragraph, int start, int length,
        string? styleId, string author)
    {
        if (styleId is not null && document.Styles?.CharacterStyles.Any(style => style.Id == styleId) != true)
            throw new InvalidDataException("找不到要应用的字符样式。");
        string text = paragraph.Text;
        if (start < 0 || length <= 0 || start > text.Length - length || !TextProofing.IsGraphemeRange(text, start, start + length) ||
            !TextProofing.IsPlainRange(paragraph, start, start + length))
            throw new InvalidDataException("请选择完整字符组成的正文文字，选择范围内不能包含域或嵌入对象。");
        var runs = TextRevisions.Slice(paragraph.Runs, start, length);
        if (runs.All(run => run.Format.CharacterStyleId == styleId)) return null;
        var replacement = runs.Select(run => run with { Format = run.Format with { CharacterStyleId = styleId } }).ToImmutableArray();
        return new ReviseText(paragraph.Id, start, length, replacement, author, DateTimeOffset.UtcNow, Guid.NewGuid()) { RespectTracking = true };
    }

    private static EditResult ApplyStyleEdit(WorksSession session, DocumentEdit edit, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.styles", [edit]));
    }

    private static TextDocument StyleDocument(WorksSession session, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.GetSnapshot(revision).Document as TextDocument ??
            throw new ArgumentException("样式操作需要正文会话。", nameof(session));
    }

    internal static TextStyleProperties ResolveParagraphStyle(TextDocument document, TextParagraph paragraph, TextStyleResolver styles)
    {
        if (document.Paragraphs.Contains(paragraph)) return styles.ForParagraph(paragraph);
        var tableStyles = new TextTableStyleResolver(document.TableStyles);
        foreach (var table in document.Tables)
            foreach (var slot in new TextTableGrid(table).Owners())
                if (slot.Cell.Paragraphs.Contains(paragraph))
                {
                    var selected = tableStyles.ForTable(table).Resolve(slot);
                    var resolved = styles.ForParagraph(paragraph, selected.Text);
                    return resolved with { Bold = resolved.Bold ?? table.Rows[slot.Row].Header };
                }
        return styles.ForParagraph(paragraph);
    }
}
