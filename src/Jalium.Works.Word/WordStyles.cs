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
        return new(resolver.StyleFor(paragraph), style, TextStyleResolver.Alignment(paragraph, style),
            paragraph.OutlineLevel ?? style.OutlineLevel);
    }

    /// <summary>Resolves a run's direct formatting against its paragraph style in the requested revision.</summary>
    public static TextFormat GetEffectiveRunFormat(WorksSession session, Guid paragraphId, int runIndex, long? revision = null)
    {
        var document = StyleDocument(session, revision);
        var paragraph = TextProofing.Find(document, paragraphId);
        if ((uint)runIndex >= (uint)paragraph.Runs.Length) throw new ArgumentOutOfRangeException(nameof(runIndex));
        var styles = new TextStyleResolver(document.Styles ?? TextStyleResolver.BuiltIn);
        return TextStyleResolver.EffectiveRun(paragraph.Runs[runIndex].Format, ResolveParagraphStyle(document, paragraph, styles));
    }

    /// <summary>Creates or updates a style. Descendants are resolved from the new definition.</summary>
    public static EditResult SetParagraphStyle(WorksSession session, TextParagraphStyle style, long? expectedRevision = null) =>
        ApplyStyleEdit(session, new SetTextParagraphStyle(style), expectedRevision);

    /// <summary>Applies a style to a paragraph while retaining direct character and paragraph formatting.</summary>
    public static EditResult ApplyParagraphStyle(WorksSession session, Guid paragraphId, string? styleId, long? expectedRevision = null) =>
        ApplyStyleEdit(session, new SetTextParagraphStyleAssignment(paragraphId, styleId), expectedRevision);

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

    private static TextStyleProperties ResolveParagraphStyle(TextDocument document, TextParagraph paragraph, TextStyleResolver styles)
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
