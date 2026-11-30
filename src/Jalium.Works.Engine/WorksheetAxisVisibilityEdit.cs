using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Changes manual visibility without clearing filters or worksheet outline groups.</summary>
public sealed record SetWorksheetAxisVisibility(Guid SheetId, WorksheetAxis Axis, ImmutableArray<CellRange> Areas, bool Hidden) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Enum.IsDefined(Axis)) throw new ArgumentOutOfRangeException(nameof(Axis));
        if (Areas.IsDefaultOrEmpty) throw new ArgumentException("请选择需要隐藏或显示的行列。", nameof(Areas));
        var selection = WorksheetSelection.Create(Areas);
        int sheetIndex = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[sheetIndex];
        if (sheet.IsChartSheet) throw new InvalidOperationException("独立图表工作表不包含可隐藏的行列。");

        bool rows = Axis == WorksheetAxis.Row;
        var current = rows ? sheet.ManuallyHiddenRows : sheet.ManuallyHiddenColumns;
        ImmutableArray<int> manual = Hidden ? HidePositions(current) : [.. current.Where(position => !Selected(position))];
        var collapsed = sheet.Outline?.CollapsedPositions(Axis) ?? [];
        int limit = WorksheetOutline.Limit(Axis);
        if (manual.Length + collapsed.Length >= limit && manual.Union(collapsed).Count() >= limit)
            throw new InvalidOperationException(rows ? "工作表至少需要一个未隐藏的行。" : "工作表至少需要一个未隐藏的列。");

        var widths = !rows && !Hidden
            ? sheet.ColumnWidths.RemoveRange(sheet.ColumnWidths.Where(item => item.Value == 0 && Selected(item.Key)).Select(item => item.Key))
            : sheet.ColumnWidths;
        if (manual.SequenceEqual(current) && ReferenceEquals(widths, sheet.ColumnWidths)) return workbook;
        var updated = rows ? sheet with { ManuallyHiddenRows = manual } : sheet with { ManuallyHiddenColumns = manual, ColumnWidths = widths };
        if (!ReferenceEquals(widths, sheet.ColumnWidths))
            updated = WorksheetDrawings.Rebase(sheet, WorkbookCharts.PreserveAnchorGeometry(sheet, updated with { AutomaticRowHeights = null }));
        return workbook with { Sheets = workbook.Sheets.SetItem(sheetIndex, updated) };

        bool Selected(int position) => rows ? selection.HasSelectedRow(position) : selection.HasSelectedColumn(position);

        ImmutableArray<int> HidePositions(ImmutableArray<int> hidden)
        {
            var positions = new SortedSet<int>(hidden);
            int end = -1;
            foreach (var (first, last) in selection.Areas
                .Select(area => rows ? (First: area.Top, Last: area.Bottom) : (First: area.Left, Last: area.Right))
                .OrderBy(span => span.First))
            {
                for (int position = Math.Max(first, end + 1); position <= last; position++) positions.Add(position);
                end = Math.Max(end, last);
            }
            return [.. positions];
        }
    }
}
