using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Reads a cell's paragraphs. Covered coordinates resolve to the merged cell's origin.</summary>
    public static SlideRichText GetTableCellRichText(WorksSession session, Guid slideId, Guid tableId, int row, int column,
        long? revision = null)
    {
        var table = RichTextTable(GetDocument(session, revision), slideId, tableId);
        var target = table.ResolveCell(row, column);
        var cell = table.Rows[target.Top].Cells[target.Left];
        return cell.RichText ?? SlideRichText.FromPlainText(cell.Text);
    }

    /// <summary>Updates a cell's paragraphs and character styles in one undoable revision.</summary>
    public static EditResult SetTableCellRichText(WorksSession session, Guid slideId, Guid tableId, int row, int column,
        SlideRichText content, long? expectedRevision = null) =>
        SetTableCellRichTextWithPictures(session, slideId, tableId, row, column, content, default, expectedRevision);

    /// <summary>Updates a cell's text and any new embedded picture markers in one undoable revision.</summary>
    public static EditResult SetTableCellRichTextWithPictures(WorksSession session, Guid slideId, Guid tableId, int row, int column,
        SlideRichText content, ImmutableArray<RasterAsset> pictures, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(content);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("仅演示文稿支持幻灯片表格。", nameof(session));
        var table = RichTextTable(deck, slideId, tableId);
        var target = table.ResolveCell(row, column);
        var updated = table.WithCell(row, column, table.Rows[target.Top].Cells[target.Left].WithRichText(content));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.table-cell-rich-text",
            [new SetSlideTable(slideId, tableId, updated, ResizeWithTable: false) { AddAssets = pictures }]));
    }

    private static SlideTable RichTextTable(PresentationDocument deck, Guid slideId, Guid tableId) =>
        deck.Slides.FirstOrDefault(item => item.Id == slideId)?.Objects.FirstOrDefault(item => item.Id == tableId)?.Table ??
        throw new ArgumentException("未找到幻灯片表格。", nameof(tableId));
}
