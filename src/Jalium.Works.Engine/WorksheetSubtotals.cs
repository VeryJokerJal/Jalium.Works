using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum WorksheetSubtotalFunction { Average = 1, CountNumbers = 2, CountNonempty = 3, Maximum = 4, Minimum = 5, Sum = 9 }

/// <summary>Inserts subtotal rows after or before each run of equal values in the grouping column.</summary>
public sealed record InsertWorksheetSubtotals(Guid SheetId, CellRange Source, int GroupColumn,
    ImmutableArray<int> ValueColumns, WorksheetSubtotalFunction Function = WorksheetSubtotalFunction.Sum,
    bool HasHeader = true) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int sheetIndex = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[sheetIndex];
        int first = Source.Top + (HasHeader ? 1 : 0);
        if (!Source.Start.IsValid || !Source.End.IsValid || Source.Count > 20_000 || first > Source.Bottom ||
            GroupColumn < Source.Left || GroupColumn > Source.Right || !Enum.IsDefined(Function) ||
            ValueColumns.IsDefaultOrEmpty || ValueColumns.Length > 16 ||
            ValueColumns.Distinct().Count() != ValueColumns.Length ||
            ValueColumns.Any(column => column < Source.Left || column > Source.Right || column == GroupColumn))
            throw new ArgumentException("请选择明细区域、分组列和一个或多个其他汇总列。");
        if (sheet.Merges.Any(merge => Overlaps(merge.Range, Source)) || sheet.Tables.Any(table => Overlaps(table.Range, Source)))
            throw new InvalidDataException("请先移除明细区域内的合并单元格或转换结构化表格。");

        var calculation = new WorkbookCalculation(workbook);
        var groups = new List<(int First, int Last, FormulaValue Key)>();
        var key = calculation.Value(SheetId, new(first, GroupColumn));
        for (int row = first + 1; row <= Source.Bottom; row++)
        {
            var next = calculation.Value(SheetId, new(row, GroupColumn));
            if (EqualKey(key, next)) continue;
            groups.Add((first, row - 1, key));
            if (groups.Count >= 128) throw new InvalidDataException("分类汇总最多支持 128 个连续分组。");
            first = row;
            key = next;
        }
        groups.Add((first, Source.Bottom, key));
        if (groups.Any(group => group.Key.Kind == FormulaValueKind.Error) ||
            (long)workbook.Sheets.Sum(item => item.Cells.Count) * groups.Count > 12_000_000)
            throw new InvalidDataException("分组列含错误值，或需要移位的单元格超过分类汇总预算。");

        bool after = sheet.Outline?.SummaryBelow ?? true;
        var working = workbook;
        for (int index = groups.Count - 1; index >= 0; index--)
        {
            var group = groups[index];
            working = (WorkbookDocument)new WorksheetStructureChange(WorksheetAxis.Row,
                after ? group.Last + 1 : group.First, 1, Insert: true).Apply(working, SheetId);
        }
        var revised = working.Sheets[sheetIndex];
        var cells = revised.Cells.ToBuilder();
        var outline = revised.Outline ?? WorksheetOutline.Empty;
        for (int index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            int start = group.First + index + (after ? 0 : 1), end = group.Last + index + (after ? 0 : 1);
            int summary = after ? end + 1 : start - 1;
            outline = outline.Group(WorksheetAxis.Row, start, end);
            string label = group.Key.Kind == FormulaValueKind.Blank ? "空白" : group.Key.Display(culture: CultureInfo.InvariantCulture);
            cells[new(summary, GroupColumn)] = new Cell(label + " 小计", CellValueKind.Text, new CellStyle(Bold: true));
            foreach (int column in ValueColumns)
            {
                var range = new CellRange(new(start, column), new(end, column));
                cells[new(summary, column)] = new Cell(FormattableString.Invariant($"=SUBTOTAL({(int)Function},{range})"),
                    Style: (revised.Cells.GetValueOrDefault(new(start, column))?.Style ?? new CellStyle()) with { Bold = true });
            }
        }
        return working with { Sheets = working.Sheets.SetItem(sheetIndex, revised with { Cells = cells.ToImmutable(), Outline = outline }) };
    }

    private static bool Overlaps(CellRange left, CellRange right) =>
        left.Top <= right.Bottom && left.Bottom >= right.Top && left.Left <= right.Right && left.Right >= right.Left;

    private static bool EqualKey(FormulaValue left, FormulaValue right) => left == right ||
        left.Kind == FormulaValueKind.Text && right.Kind == FormulaValueKind.Text &&
        string.Equals(left.Text, right.Text, StringComparison.OrdinalIgnoreCase);
}
