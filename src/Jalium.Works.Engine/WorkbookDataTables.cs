using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>A worksheet what-if table whose top row and left column contain input values or source formulas.</summary>
public sealed record WorksheetDataTable(Guid Id, CellRange Range, CellAddress? RowInput, CellAddress? ColumnInput)
{
    [JsonIgnore]
    public CellRange Output => new(new(Range.Top + 1, Range.Left + 1), new(Range.Bottom, Range.Right));

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<FormulaValue?> ImportedResults { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetDataTableResults? CalculatedResults { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ResultsUnverified { get; init; }

    internal int ResultIndex(CellAddress address) =>
        (address.Row - Output.Top) * (Range.Right - Range.Left) + address.Column - Output.Left;

    internal bool HasSameDefinition(WorksheetDataTable other) =>
        Id == other.Id && Range == other.Range && RowInput == other.RowInput && ColumnInput == other.ColumnInput;
}

public sealed record WorksheetDataTableResults(long Revision, ImmutableArray<FormulaValue> Values);

public sealed class WorksheetDataTableEditException(CellRange range, string message) : InvalidOperationException(message)
{
    public CellRange Range { get; } = range;
}

public sealed record SetWorksheetDataTable(Guid SheetId, Guid TableId, CellRange Range,
    CellAddress? RowInput, CellAddress? ColumnInput) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, TableId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument book) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(book.Sheets, item => item.Id == SheetId);
        var sheet = book.Sheets[index];
        var table = new WorksheetDataTable(TableId, Range, RowInput, ColumnInput);
        var previous = sheet.DataTables.FirstOrDefault(item => item.Id == TableId);
        if (previous is not null && previous.Range == Range && previous.RowInput == RowInput && previous.ColumnInput == ColumnInput)
            return book;
        if (!WorkbookDataTables.ValidDefinition(table))
            throw new WorksheetDataTableEditException(Range, "选择包含标题行和标题列的区域，输入格需要在区域之外。");
        if (new WorkbookCalculation(book).Spills(sheet.Id).Any(spill => !spill.IsBlocked && spill.Range is { } range &&
            range.Intersects(table.Output)))
            throw new WorksheetDataTableEditException(Range, "模拟运算表的结果区域与动态溢出范围重叠。");
        var tables = previous is null ? sheet.DataTables.Add(table) : sheet.DataTables.Replace(previous, table);
        var sheets = book.Sheets.SetItem(index, sheet with { DataTables = tables });
        WorkbookDataTables.Validate(sheets);
        return book with { Sheets = sheets };
    }
}

public sealed record DeleteWorksheetDataTable(Guid SheetId, Guid TableId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, TableId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument book) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(book.Sheets, item => item.Id == SheetId);
        var sheet = book.Sheets[index];
        var table = sheet.DataTables.FirstOrDefault(item => item.Id == TableId)
            ?? throw new WorksheetDataTableEditException(default, "找不到模拟运算表。");
        return book with { Sheets = book.Sheets.SetItem(index, sheet with { DataTables = sheet.DataTables.Remove(table) }) };
    }
}

internal static class WorkbookDataTables
{
    internal const int MaximumResults = WorkbookLegacyArrays.MaximumArrayCells;
    internal const int MaximumWorkbookResults = WorkbookLegacyArrays.MaximumWorkbookArrayCells;

    internal static bool ValidDefinition(WorksheetDataTable table) =>
        table.Id != Guid.Empty && table.Range.Start.IsValid && table.Range.End.IsValid &&
        table.Range.Top == table.Range.Start.Row && table.Range.Left == table.Range.Start.Column &&
        table.Range.Top < table.Range.Bottom && table.Range.Left < table.Range.Right &&
        table.Output.Count <= MaximumResults && (table.RowInput is not null || table.ColumnInput is not null) &&
        ValidInput(table.RowInput, table.Range) && ValidInput(table.ColumnInput, table.Range) &&
        (table.RowInput is null || table.RowInput != table.ColumnInput);

    private static bool ValidInput(CellAddress? input, CellRange range) =>
        input is null || input.Value.IsValid && !range.Contains(input.Value);

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        var ids = sheets.Select(sheet => sheet.Id).ToHashSet();
        int results = 0, count = 0;
        foreach (var sheet in sheets)
        {
            if (sheet.DataTables.IsDefault) throw new InvalidDataException("模拟运算表集合无效。");
            for (int index = 0; index < sheet.DataTables.Length; index++)
            {
                var table = sheet.DataTables[index];
                if (table is null || sheet.IsChartSheet || !ValidDefinition(table) || !ids.Add(table.Id) ||
                    ++count > WorkbookLegacyArrays.MaximumArrays || (results += (int)table.Output.Count) > MaximumWorkbookResults ||
                    sheet.DataTables.Take(index).Any(other => other.Range.Intersects(table.Range)) ||
                    sheet.Merges.Any(item => item.Range.Intersects(table.Range)) ||
                    sheet.Tables.Any(item => item.Range.Intersects(table.Range)) ||
                    sheet.PivotTables.Any(item => item.Output.Intersects(table.Range)) ||
                    sheet.ArrayFormulas.Any(item => item.Range.Intersects(table.Range)) ||
                    !table.ImportedResults.IsDefault && (table.ImportedResults.Length != table.Output.Count ||
                        table.ImportedResults.Any(value => value is { } stored && !WorkbookFormulaResult.ValidValue(stored))) ||
                    table.CalculatedResults is { } calculated && (calculated.Revision < 0 || calculated.Values.IsDefault ||
                        calculated.Values.Length != table.Output.Count || calculated.Values.Any(value => !WorkbookFormulaResult.ValidValue(value))) ||
                    WorkbookLegacyArrays.Addresses(table.Output).Any(address => sheet.Cells.GetValueOrDefault(address) is { Input.Length: > 0 }))
                    throw new InvalidDataException("模拟运算表的范围、输入格或结果区域无效，或与现有内容重叠。");
            }
            foreach (var table in sheet.DataTables)
                if (InvalidInput(sheet, table.RowInput) || InvalidInput(sheet, table.ColumnInput))
                    throw new InvalidDataException("模拟运算表需要可独立赋值的输入格。");
        }
    }

    internal static void ValidateEdit(WorkbookDocument before, WorkbookDocument after)
    {
        if (ReferenceEquals(before, after) || !after.Sheets.Any(sheet => !sheet.DataTables.IsEmpty)) return;
        foreach (var sheet in after.Sheets)
        {
            if (sheet.DataTables.IsEmpty) continue;
            var old = before.Sheets.FirstOrDefault(item => item.Id == sheet.Id);
            if (old is not null && ReferenceEquals(old.Cells, sheet.Cells) && old.DataTables == sheet.DataTables &&
                old.ArrayFormulas == sheet.ArrayFormulas && old.Merges == sheet.Merges &&
                old.Tables == sheet.Tables && old.PivotTables == sheet.PivotTables) continue;
            Validate(after.Sheets);
            return;
        }
    }

    internal static WorkbookDocument MaterializeResults(WorkbookDocument workbook, CancellationToken cancellationToken)
    {
        if (workbook.Sheets.All(sheet => sheet.DataTables.IsEmpty)) return workbook;
        var calculation = new WorkbookCalculation(workbook, cancellationToken);
        var sheets = workbook.Sheets.ToBuilder();
        for (int index = 0; index < sheets.Count; index++)
        {
            var sheet = sheets[index];
            if (sheet.DataTables.IsEmpty) continue;
            var cells = sheet.Cells.ToBuilder();
            foreach (var table in sheet.DataTables)
            foreach (var address in WorkbookLegacyArrays.Addresses(table.Output))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var value = calculation.Inspect(sheet.Id, address).DisplayValue.ToCell(cells.GetValueOrDefault(address)?.Style);
                if (value is not null) cells[address] = value;
            }
            if (cells.Count > DocumentValidation.MaximumCells)
                throw new InvalidDataException("导出的模拟运算结果超出单元格预算。");
            sheets[index] = sheet with { Cells = cells.ToImmutable(), DataTables = [] };
        }
        return workbook with { Sheets = sheets.MoveToImmutable() };
    }

    internal static void ReportMaterialization(WorkbookDocument workbook, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (workbook.Sheets.Any(sheet => !sheet.DataTables.IsEmpty))
            notices.Add(new("EXPORT-DATA-TABLE", "模拟运算表", CompatibilityImpact.PotentialLoss,
                "此格式写入模拟运算表的显示值。XLSX 和 JWORK 保留输入格及计算关系。"));
    }

    private static bool InvalidInput(Worksheet sheet, CellAddress? address) => address is { } cell &&
        (sheet.DataTableAt(cell) is not null || sheet.ArrayFormulaAt(cell) is not null || sheet.PivotAt(cell) is not null ||
         sheet.Merges.Any(merge => merge.Range.Contains(cell)));

    internal static void CheckEdits(Worksheet sheet, ImmutableDictionary<CellAddress, Cell?> edits)
    {
        if (sheet.DataTables.IsEmpty) return;
        foreach (var (address, replacement) in edits)
            if (sheet.DataTableAt(address) is { } table && Cell.ContentChanged(sheet.Cells.GetValueOrDefault(address), replacement))
                throw new WorksheetDataTableEditException(table.Range, $"不能改写模拟运算表的结果格 {address}。");
    }

    internal static void GuardRegion(Worksheet sheet, CellRange range)
    {
        if (sheet.DataTables.FirstOrDefault(table => table.Range.Intersects(range)) is { } table)
            throw new WorksheetDataTableEditException(table.Range, "此操作会拆分模拟运算表。请先删除该运算表。");
    }

    internal static Worksheet Rebase(Worksheet sheet, WorksheetStructureChange change)
    {
        if (sheet.DataTables.IsEmpty) return sheet;
        var tables = sheet.DataTables;
        for (int index = 0; index < tables.Length; index++)
        {
            var table = tables[index];
            int start = change.Coordinate(table.Range.Start), end = change.Coordinate(table.Range.End);
            if (change.Reorder is { } move && !move.IsTranslation(start, end) ||
                change.MoveCoordinate(start) is not { } first || change.MoveCoordinate(end) is not { } last || last - first != end - start)
                throw new WorksheetDataTableEditException(table.Range, "不能插入、删除或移动穿过模拟运算表的行列。");
            var range = new CellRange(change.At(table.Range.Start, first), change.At(table.Range.End, last));
            var rowInput = RebaseInput(table.RowInput, table.Range, change);
            var columnInput = RebaseInput(table.ColumnInput, table.Range, change);
            if (range != table.Range || rowInput != table.RowInput || columnInput != table.ColumnInput)
                tables = tables.SetItem(index, table with { Range = range, RowInput = rowInput, ColumnInput = columnInput });
        }
        return tables == sheet.DataTables ? sheet : sheet with { DataTables = tables };
    }

    private static CellAddress? RebaseInput(CellAddress? address, CellRange range, WorksheetStructureChange change)
    {
        if (address is not { } input) return null;
        if (change.MoveCoordinate(change.Coordinate(input)) is not { } position)
            throw new WorksheetDataTableEditException(range, $"单元格 {input} 是模拟运算表的输入格。");
        return change.At(input, position);
    }
}
