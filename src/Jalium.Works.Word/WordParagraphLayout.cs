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
        var layout = TextStyleResolver.Layout(paragraph, styles.ForParagraph(paragraph, tableStyle));
        var marker = TextNumbering.Resolve(document).GetValueOrDefault(paragraph.Id);
        return layout with { LeftIndent = layout.LeftIndent ?? marker?.TextIndent,
            FirstLineIndent = layout.FirstLineIndent ?? -marker?.HangingIndent };
    }

    /// <summary>Updates the paragraph's direct geometry and optional alignment in one undoable edit.</summary>
    public static EditResult SetParagraphLayout(WorksSession session, Guid paragraphId, TextParagraphLayout? layout,
        ParagraphAlignment? alignment = null, long? expectedRevision = null, bool inheritAlignment = false) =>
        ApplyParagraphLayout(session, new SetTextParagraphLayout(paragraphId, layout, alignment, inheritAlignment), expectedRevision);

    /// <summary>Sets the document-wide interval for automatic tab stops, in points.</summary>
    public static EditResult SetDefaultTabWidth(WorksSession session, double? width, long? expectedRevision = null) =>
        ApplyParagraphLayout(session, new SetTextDefaultTabWidth(width), expectedRevision);

    private static EditResult ApplyParagraphLayout(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.paragraph-layout", [edit]));
    }
}
