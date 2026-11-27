using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Maps rich clipboard paragraphs and tables to an editable cell range for review.</summary>
    public static WorksheetTablePastePreview PreviewPasteRich(WorksSession session, Guid sheetId, CellAddress destination,
        WorksRichClipboard source, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteRich(session.GetSnapshot(revision), sheetId, destination, source);
    }

    internal static WorksheetTablePastePreview PreviewPasteRich(DocumentSnapshot snapshot, Guid sheetId, CellAddress destination,
        WorksRichClipboard source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Blocks.IsEmpty) throw new InvalidDataException("剪贴板中没有可粘贴的表格、文字或图片。");
        int columns = source.Blocks.OfType<WorksRichTable>().Select(table => table.Table.ColumnWidths.Length).DefaultIfEmpty(1).Max();
        int total = source.Blocks.Sum(block => block is WorksRichTable table ? table.Table.Rows.Length : 1);
        if ((long)columns * total > WorksClipboard.MaximumTableCells)
            throw new InvalidDataException("HTML 转换后的区域超出 20,000 个单元格的容量。");
        double cellWidth = WorksheetGridLayout.ColumnWidth * WorksheetGridLayout.PointsPerPixel;
        var widths = source.Blocks.OfType<WorksRichTable>()
            .OrderByDescending(table => table.Table.ColumnWidths.Length).FirstOrDefault()?.Table.ColumnWidths ?? [cellWidth];
        var rows = ImmutableArray.CreateBuilder<WorksTableClipboardRow>(total);
        var spans = new Dictionary<CellAddress, int>();
        var notices = source.Notices.ToBuilder();
        bool paragraphs = false;
        foreach (var block in source.Blocks)
        {
            WorksTableClipboard projected;
            switch (block)
            {
                case WorksRichTable rich:
                    projected = WorksClipboard.ProjectTable(rich.Table, source.Assets);
                    for (int row = 0; row < rich.Table.Rows.Length; row++)
                    {
                        int column = 0;
                        foreach (var cell in rich.Table.Rows[row].Cells)
                        {
                            if (rich.RowSpans.TryGetValue(cell.Id, out int height))
                                spans.Add(new(rows.Count + row, column), height);
                            column += cell.ColumnSpan;
                        }
                    }
                    break;
                case WorksRichParagraph paragraph:
                    var paragraphCell = new TextTableCell(Guid.NewGuid(), [paragraph.Paragraph]);
                    var rowModel = new TextTableRow(Guid.NewGuid(), [paragraphCell]);
                    projected = WorksClipboard.ProjectTable(new(Guid.NewGuid(), null, [cellWidth], [rowModel]), source.Assets);
                    paragraphs = true;
                    break;
                default:
                    throw new InvalidDataException("无法识别剪贴板结构。");
            }
            notices.AddRange(projected.Notices);
            int padding = columns - projected.ColumnWidths.Length;
            foreach (var row in projected.Rows)
                rows.Add(padding == 0 ? row : row with
                {
                    Cells = row.Cells.AddRange(Enumerable.Repeat(new WorksTableClipboardCell("", 1, null, []), padding))
                });
        }
        if (paragraphs && columns > 1)
            notices.Add(new("SHEET-HTML-PARAGRAPHS", "表格外的段落会按原顺序放入区域首列，其余单元格留空。"));
        var result = new WorksTableClipboard(widths, rows.MoveToImmutable(), source.Assets,
            notices.DistinctBy(item => item.Code).ToImmutableArray());
        return PreviewPasteTable(snapshot, sheetId, destination, result, spans);
    }
}
