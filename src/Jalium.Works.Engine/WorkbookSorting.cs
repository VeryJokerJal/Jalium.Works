using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum SortDirection { Ascending, Descending }
public sealed record SheetSortKey(int Column, SortDirection Direction = SortDirection.Ascending);

/// <summary>Reorders complete records within a rectangular selection, leaving a declared header in place.</summary>
public sealed record SortRows(Guid SheetId, CellRange Range, ImmutableArray<SheetSortKey> Keys, bool FirstRowIsHeader = false) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Range.Start.IsValid || !Range.End.IsValid || Range.Count > 20_000)
            throw new InvalidDataException("一次排序最多支持 20,000 个有效单元格。");
        if (Keys.IsDefaultOrEmpty || Keys.Length > 8 || Keys.Any(key => key is null || key.Column < Range.Left || key.Column > Range.Right ||
            !Enum.IsDefined(key.Direction)) || Keys.Select(key => key.Column).Distinct().Count() != Keys.Length)
            throw new ArgumentException("排序需要 1–8 个位于选区内的不同列。", nameof(Keys));

        var sheet = workbook.Sheets[DocumentValidation.IndexOf(workbook.Sheets, candidate => candidate.Id == SheetId)];
        if (sheet.Merges.FirstOrDefault(merge => merge.Range.Intersects(Range)) is { } merged)
            throw new WorksheetMergeException(merged.Range, "选区包含合并单元格。请先取消合并再排序。");
        int first = Range.Top + (FirstRowIsHeader ? 1 : 0);
        int count = Range.Bottom - first + 1;
        if (count < 2)
            return workbook;

        var rows = Enumerable.Range(first, count).ToArray();
        var calculation = new WorkbookCalculation(workbook);
        var values = calculation.EvaluateBatch(sheet, rows.SelectMany(row => Keys.Select(key => new CellAddress(row, key.Column))));
        Array.Sort(rows, (left, right) =>
        {
            for (int keyIndex = 0; keyIndex < Keys.Length; keyIndex++)
            {
                var a = values[(left - first) * Keys.Length + keyIndex];
                var b = values[(right - first) * Keys.Length + keyIndex];
                int comparison = Compare(a, b, Keys[keyIndex].Direction);
                if (comparison != 0) return comparison;
            }
            return left.CompareTo(right);
        });

        var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        for (int index = 0; index < rows.Length; index++)
        {
            int origin = rows[index], destination = first + index;
            if (origin == destination) continue;
            for (int column = Range.Left; column <= Range.Right; column++)
            {
                var cell = sheet.Cells.GetValueOrDefault(new CellAddress(origin, column));
                var address = new CellAddress(destination, column);
                var result = cell is { IsFormula: true }
                    ? cell with { Input = WorkbookReferences.Relocate(cell.Input, destination - origin, 0), ImportedCache = null, ImportedCacheKind = null }
                    : cell;
                if (result is not null && sheet.Protection is { AllowFormatting: false })
                    result = result with { Style = sheet.Cells.GetValueOrDefault(address)?.Style };
                changes[address] = result;
            }
        }
        if (changes.Count == 0) return workbook;
        var updated = (WorkbookDocument)new SetCells(SheetId, changes.ToImmutable()).Apply(workbook);
        int sheetIndex = DocumentValidation.IndexOf(updated.Sheets, candidate => candidate.Id == SheetId);
        var sorted = updated.Sheets[sheetIndex];
        var annotated = WorksheetNotes.Sort(sorted, Range, first, rows);
        return ReferenceEquals(annotated, sorted) ? updated : updated with { Sheets = updated.Sheets.SetItem(sheetIndex, annotated) };
    }

    private static int Compare(FormulaValue left, FormulaValue right, SortDirection direction)
    {
        if (left.Kind == FormulaValueKind.Blank || right.Kind == FormulaValueKind.Blank)
            return (left.Kind == FormulaValueKind.Blank).CompareTo(right.Kind == FormulaValueKind.Blank);
        if (direction == SortDirection.Descending)
            (left, right) = (right, left);
        if (left.Kind != right.Kind)
            return left.Kind.CompareTo(right.Kind);
        return left.Kind is FormulaValueKind.Text or FormulaValueKind.Error
            ? string.Compare(left.Text, right.Text, StringComparison.OrdinalIgnoreCase) : left.Number.CompareTo(right.Number);
    }
}
