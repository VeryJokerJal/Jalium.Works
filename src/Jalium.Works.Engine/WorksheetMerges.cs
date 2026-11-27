using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public sealed record WorksheetMerge(Guid Id, CellRange Range)
{
    [JsonIgnore]
    public CellAddress Anchor => new(Range.Top, Range.Left);
}

public sealed class WorksheetMergeException(CellRange range, string message) : InvalidOperationException(message)
{
    public CellRange Range { get; } = range;
}

public sealed record SetWorksheetMerge(Guid SheetId, WorksheetMerge Merge, bool Center = false) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Merge is null ? [SheetId] : [SheetId, Merge.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        ArgumentNullException.ThrowIfNull(Merge);
        int index = DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var range = Merge.Range;
        var merge = Merge with { Range = new(Merge.Anchor, new CellAddress(range.Bottom, range.Right)) };
        WorkbookPivots.GuardDestination(sheet, merge.Range);
        WorkbookLegacyArrays.GuardDestination(sheet, merge.Range);
        if (sheet.Tables.Any(table => table.Range.Intersects(merge.Range)))
            throw new WorksheetMergeException(merge.Range, "结构化表格中的单元格不能合并。");
        if (WorkbookSparklines.Destinations(sheet).Any(address => address != merge.Anchor && merge.Range.Contains(address)))
            throw new WorksheetMergeException(merge.Range, "部分目标单元格已含迷你图。请先移动或删除迷你图。");
        var existing = sheet.Merges.FirstOrDefault(item => item.Id == merge.Id);
        var merges = sheet.Merges;
        if (existing != merge)
        {
            merges = existing is null ? merges.Add(merge) : merges.Replace(existing, merge);
            WorksheetMerges.Validate(merges);
            foreach (var (address, cell) in sheet.Cells)
                if (address != merge.Anchor && merge.Range.Contains(address) && cell.Input.Length != 0)
                    throw new WorksheetMergeException(merge.Range, $"单元格 {address} 已有内容。请先移动它的内容。");
        }
        var cells = sheet.Cells;
        if (Center)
        {
            var cell = cells.GetValueOrDefault(merge.Anchor) ?? new Cell("");
            var style = cell.Style ?? new CellStyle();
            if (style.HorizontalAlignment != CellHorizontalAlignment.Center)
            {
                cells = cells.SetItem(merge.Anchor, cell with { Style = style with { HorizontalAlignment = CellHorizontalAlignment.Center } });
                if (cells.Count > DocumentValidation.MaximumCells)
                    throw new InvalidDataException("工作表超出单元格预算。");
            }
        }
        return merges == sheet.Merges && cells == sheet.Cells ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Merges = merges, Cells = cells }) };
    }
}

public sealed record DeleteWorksheetMerge(Guid SheetId, Guid MergeId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, MergeId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == SheetId);
        var sheet = workbook.Sheets[index];
        int merge = DocumentValidation.IndexOf(sheet.Merges, item => item.Id == MergeId);
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Merges = sheet.Merges.RemoveAt(merge) }) };
    }
}

internal static class WorksheetMerges
{
    internal const int MaximumMerges = 2048;

    internal static bool ValidRange(CellRange range) => range.Start.IsValid && range.End.IsValid && range.Count > 1;

    internal static void Validate(ImmutableArray<WorksheetMerge> merges)
    {
        if (merges.IsDefault || merges.Length > MaximumMerges)
            throw new InvalidDataException("合并区域数量超出预算。");
        var ids = new HashSet<Guid>();
        for (int index = 0; index < merges.Length; index++)
        {
            var merge = merges[index];
            if (merge is null || !ValidRange(merge.Range) || merge.Id == Guid.Empty || !ids.Add(merge.Id))
                throw new InvalidDataException("合并区域的范围或标识无效。");
            for (int earlier = 0; earlier < index; earlier++)
                if (merge.Range.Intersects(merges[earlier].Range))
                    throw new WorksheetMergeException(merge.Range, "此选区与已有的合并区域重叠。");
        }
    }

    internal static void CheckEdits(Worksheet sheet, ImmutableDictionary<CellAddress, Cell?> changes)
    {
        if (sheet.Merges.IsEmpty) return;
        foreach (var (address, cell) in changes)
        {
            var previous = sheet.Cells.GetValueOrDefault(address);
            if (!Cell.ContentChanged(previous, cell)) continue;
            if (sheet.MergeAt(address) is { } merge && address != merge.Anchor)
                throw new WorksheetMergeException(merge.Range, $"单元格 {address} 位于合并区域内。请编辑 {merge.Anchor} 或取消合并。");
        }
    }

    internal static CellRange Expand(ImmutableArray<WorksheetMerge> merges, CellRange selection)
    {
        CellRange expanded = selection;
        bool changed;
        do
        {
            changed = false;
            foreach (var merge in merges)
            {
                var range = merge.Range;
                if (!expanded.Intersects(range) || expanded.Contains(merge.Anchor) && expanded.Contains(new(range.Bottom, range.Right)))
                    continue;
                expanded = new CellRange(new(Math.Min(expanded.Top, range.Top), Math.Min(expanded.Left, range.Left)),
                    new(Math.Max(expanded.Bottom, range.Bottom), Math.Max(expanded.Right, range.Right)));
                changed = true;
            }
        } while (changed);
        return expanded;
    }
}
