using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Reads the effective overrides and list indentation for a body or table paragraph.</summary>
    public static TextParagraphLayout GetEffectiveParagraphLayout(WorksSession session, Guid paragraphId, long? revision = null)
    {
        var document = GetDocument(session, revision);
        var paragraph = TextComments.Paragraphs(document).FirstOrDefault(item => item.Id == paragraphId) ??
            throw new ArgumentException("找不到要查询的段落。", nameof(paragraphId));
        TextStyleProperties? tableStyle = null;
        var table = document.Tables.FirstOrDefault(item => item.Rows.Any(row =>
            row.Cells.Any(cell => cell.Paragraphs.Any(model => model.Id == paragraphId))));
        if (table is not null)
        {
            var slot = new TextTableGrid(table).Owners().First(owner => owner.Cell.Paragraphs.Any(item => item.Id == paragraphId));
            tableStyle = new TextTableStyleResolver(document.TableStyles).ForTable(table).Resolve(slot).Text;
        }
        var styles = new TextStyleResolver(document.Styles);
        var marker = TextNumbering.Resolve(document).GetValueOrDefault(paragraph.Id);
        return TextStyleResolver.Layout(paragraph, styles.ForParagraph(paragraph, tableStyle), marker);
    }

    /// <summary>Updates the paragraph's direct geometry and optional alignment in one undoable edit.</summary>
    public static EditResult SetParagraphLayout(WorksSession session, Guid paragraphId, TextParagraphLayout? layout,
        ParagraphAlignment? alignment = null, long? expectedRevision = null, bool inheritAlignment = false) =>
        ApplyParagraphLayout(session, new SetTextParagraphLayout(paragraphId, layout, alignment, inheritAlignment)
            { RevisionAuthor = "Works SDK", RevisionTime = DateTimeOffset.UtcNow }, expectedRevision);

    /// <summary>Sets the direction of a body or table paragraph without replacing its other direct formatting.
    /// Pass null to restore direction inheritance.</summary>
    public static EditResult SetParagraphDirection(WorksSession session, Guid paragraphId, bool? rightToLeft,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("段落书写方向需要文字文档。", nameof(session));
        var paragraph = TextComments.Paragraphs(document).FirstOrDefault(item => item.Id == paragraphId) ??
            throw new ArgumentException("找不到要设置的段落。", nameof(paragraphId));
        var layout = (paragraph.Layout ?? TextParagraphLayout.Empty) with { RightToLeft = rightToLeft };
        return SetParagraphLayout(session, paragraphId, layout, expectedRevision: snapshot.Revision);
    }

    /// <summary>Sets the document-wide interval for automatic tab stops, in points.</summary>
    public static EditResult SetDefaultTabWidth(WorksSession session, double? width, long? expectedRevision = null) =>
        ApplyParagraphLayout(session, new SetTextDefaultTabWidth(width), expectedRevision);

    /// <summary>Updates geometry for one level of a list instance, retaining its numbering and start overrides.</summary>
    public static EditResult SetListLevelLayout(WorksSession session, Guid listId, int level, TextParagraphLayout? layout,
        ParagraphAlignment? alignment = null, long? expectedRevision = null, bool restoreStyle = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var document = snapshot.Document as TextDocument ?? throw new ArgumentException("列表格式需要正文会话。", nameof(session));
        return ApplyParagraphLayout(session, CreateListLevelLayoutEdit(document, listId, level, layout, alignment, restoreStyle), snapshot.Revision);
    }

    internal static (TextListInstance? List, TextListLevel? Style, TextListLevelOverride? Override) ListLevel(
        TextDocument document, Guid listId, int level)
    {
        var list = document.Lists.FirstOrDefault(item => item.Id == listId);
        if (list is null) return default;
        var style = level is >= 0 and < TextNumbering.LevelLimit ? new TextListDefinitions(document).ForStyle(list.StyleId)?[level] : null;
        return (list, style, list.Overrides.FirstOrDefault(item => item.Level == level));
    }

    internal static SetTextList CreateListLevelLayoutEdit(TextDocument document, Guid listId, int level, TextParagraphLayout? layout,
        ParagraphAlignment? alignment, bool restoreStyle)
    {
        var (list, style, currentOverride) = ListLevel(document, listId, level);
        if (list is null || (currentOverride?.Definition ?? style) is not { } current)
            throw new ArgumentException("找不到要设置的列表级别。", nameof(level));

        var previous = TextNumbering.LevelLayout(current);
        if (layout is not null && layout.Tabs.SequenceEqual(previous.Tabs))
            layout = layout with { Tabs = previous.Tabs };
        if (layout == previous) layout = current.Layout;
        var next = restoreStyle
            ? current with
            {
                Layout = style?.Layout,
                ParagraphAlignment = style?.ParagraphAlignment,
                TextIndent = style?.TextIndent ?? current.TextIndent,
                HangingIndent = style?.HangingIndent ?? current.HangingIndent
            }
            : current with { Layout = layout, ParagraphAlignment = alignment };
        return EditListLevel(list, style, currentOverride, current, next);
    }

    private static SetTextList EditListLevel(TextListInstance list, TextListLevel? style, TextListLevelOverride? currentOverride,
        TextListLevel current, TextListLevel next, RasterAsset? picture = null)
    {
        var assignments = ImmutableDictionary<Guid, TextListAssignment?>.Empty;
        if (next == current) return new(assignments);
        int level = current.Level;

        bool startOverridden = currentOverride?.Start.HasValue == true;
        bool equivalent = style is not null && (next == style || startOverridden && (next with { Start = style.Start }) == style);
        var replacement = new TextListLevelOverride(level, currentOverride?.Start, equivalent ? null : next);
        var overrides = list.Overrides;
        if (currentOverride is not null) overrides = overrides.Remove(currentOverride);
        if (replacement.Definition is not null || replacement.Start.HasValue) overrides = overrides.Add(replacement);
        return new(assignments, Instance: list with { Overrides = overrides }) { AddPictureAsset = picture };
    }

    private static EditResult ApplyParagraphLayout(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.paragraph-layout", [edit]));
    }
}
