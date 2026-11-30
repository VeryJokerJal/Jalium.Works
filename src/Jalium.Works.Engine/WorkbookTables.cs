using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookTableTotalsFunction { None, Sum, Min, Max, Average, Count, CountNumbers, StdDev, Variance, Custom }

public sealed record WorkbookTableColumn(string Title, string? CalculatedFormula = null,
    WorkbookTableTotalsFunction TotalsFunction = WorkbookTableTotalsFunction.None,
    string? TotalsLabel = null, string? TotalsFormula = null);

public sealed record WorkbookTableStyle(string? Name = "TableStyleMedium2", bool RowStripes = true,
    bool ColumnStripes = false, bool HighlightFirst = false, bool HighlightLast = false);

public sealed record WorkbookTable(Guid Id, string Name, CellRange Range, ImmutableArray<WorkbookTableColumn> Columns,
    bool HasTotalsRow = false, WorkbookTableStyle? Style = null)
{
    public ImmutableArray<WorksheetFilterColumn> FilterColumns { get; init; } = [];
    public bool ShowFilterButtons { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetSortState? SortState { get; init; }
    [JsonIgnore]
    public int FirstDataRow => Range.Top + 1;
    [JsonIgnore]
    public int LastDataRow => Range.Bottom - (HasTotalsRow ? 1 : 0);
    [JsonIgnore]
    public CellRange FilterRange => new(Range.Start, new(LastDataRow, Range.Right));
}

public sealed record SetWorkbookTable(Guid SheetId, WorkbookTable Table) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Table is null ? [SheetId] : [SheetId, Table.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        ArgumentNullException.ThrowIfNull(Table);
        var index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var previous = sheet.Tables.FirstOrDefault(table => table.Id == Table.Id);
        if (previous == Table) return workbook;
        WorkbookPivots.GuardDestination(sheet, Table.Range);
        WorkbookLegacyArrays.GuardDestination(sheet, Table.Range);
        if (previous is not null && (previous.Range.Top != Table.Range.Top || previous.Range.Left != Table.Range.Left ||
            previous.Range.Right != Table.Range.Right))
            throw new InvalidOperationException("此命令可调整表格的行范围。移动完整表格请使用剪切和粘贴。");
        var configured = Table with { SortState = WorksheetSorting.ForTable(Table.SortState, Table) };
        var tables = previous is null ? sheet.Tables.Add(configured) : sheet.Tables.Replace(previous, configured);
        var updated = workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Tables = tables }) };
        WorkbookTables.Validate(updated.Sheets);
        WorkbookNames.Validate(updated.DefinedNames, updated.Sheets);
        var generated = new Dictionary<CellAddress, Cell?>();
        WorkbookTables.WriteTableCells(updated.Sheets[index], Table, previous, generated);
        updated = WorkbookTables.ApplyGenerated(updated, index, generated, checkValidation: true);
        if (previous is null) return updated;
        updated = WorkbookTables.RewriteReferences(updated, sheet, previous, Table);
        WorkbookCellEdits.KeepStructuralBase(workbook, updated);
        return updated;
    }
}

public sealed record ConvertWorkbookTableToRange(Guid SheetId, Guid TableId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, TableId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        var index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var table = sheet.Tables[DocumentValidation.IndexOf(sheet.Tables, t => t.Id == TableId)];
        var rewritten = WorkbookTables.RewriteReferences(workbook, sheet, table, null);
        var converted = rewritten.Sheets[index];
        var cells = converted.Cells.ToBuilder();
        for (int row = table.Range.Top; row <= table.Range.Bottom; row++)
        for (int column = table.Range.Left; column <= table.Range.Right; column++)
        {
            var address = new CellAddress(row, column);
            var cell = cells.GetValueOrDefault(address);
            var style = WorkbookTables.DisplayStyle(table, address, cell?.Style);
            if (style is not null && style != cell?.Style) cells[address] = (cell ?? new Cell("")) with { Style = style };
        }
        if (cells.Count > DocumentValidation.MaximumCells)
            throw new InvalidDataException("转换后的工作表超出单元格预算。");
        return rewritten with { Sheets = rewritten.Sheets.SetItem(index, converted with
        {
            Cells = cells.ToImmutable(), Tables = converted.Tables.RemoveAt(sheet.Tables.IndexOf(table))
        }) };
    }
}

internal static partial class WorkbookTables
{
    internal const int MaximumTables = 256;
    internal const int MaximumColumns = 512;

    internal static bool Valid(WorkbookTable table)
    {
        var range = table.Range;
        if (table.Id == Guid.Empty || !WorkbookNames.ValidName(table.Name) ||
            !range.Start.IsValid || !range.End.IsValid || range.Start.Row != range.Top || range.Start.Column != range.Left ||
            range.Count > DocumentValidation.MaximumCells || table.HasTotalsRow && range.Bottom <= range.Top ||
            table.Columns.IsDefaultOrEmpty || table.Columns.Length > MaximumColumns || table.Columns.Length != range.Right - range.Left + 1 ||
            table.Style?.Name is { Length: > 255 } || table.FilterColumns.IsDefault ||
            table.SortState is { } sort && (!WorksheetSorting.Valid(sort) ||
                sort.Options.Orientation != WorksheetSortOrientation.Rows || sort.Range != WorksheetSorting.TableData(table)) ||
            !table.FilterColumns.IsEmpty && (!table.ShowFilterButtons || !WorksheetFilters.Valid(new WorksheetFilter(table.FilterRange, table.FilterColumns))))
            return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Columns)
            if (column is null || string.IsNullOrWhiteSpace(column.Title) || column.Title.Length > 255 ||
                column.Title.Any(char.IsControl) || !names.Add(column.Title) || !ValidFormula(column.CalculatedFormula) ||
                !ValidFormula(column.TotalsFormula) || !Enum.IsDefined(column.TotalsFunction) ||
                column.TotalsFunction == WorkbookTableTotalsFunction.Custom && column.TotalsFormula is null ||
                column.TotalsFormula is not null && column.TotalsFunction != WorkbookTableTotalsFunction.Custom ||
                column.TotalsLabel is { Length: > 255 } ||
                column.TotalsLabel is not null && column.TotalsFunction != WorkbookTableTotalsFunction.None)
                return false;
        return true;

        static bool ValidFormula(string? value) => value is null ||
            value.Length is > 1 and <= WorkbookNames.MaximumFormulaLength && value.StartsWith('=');
    }

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        var ids = sheets.Select(sheet => sheet.Id).ToHashSet();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
        {
            if (sheet.Tables.IsDefault) throw new InvalidDataException("结构化表格集合无效。");
            for (int index = 0; index < sheet.Tables.Length; index++)
            {
                var table = sheet.Tables[index];
                if (table is null || !Valid(table) || !ids.Add(table.Id) || !names.Add(table.Name) ||
                    names.Count > MaximumTables || sheet.Merges.Any(merge => table.Range.Intersects(merge.Range)) ||
                    sheet.Tables.Take(index).Any(other => table.Range.Intersects(other.Range)))
                    throw new InvalidDataException("结构化表格的名称、列定义或范围无效，或与其他表格或合并区域重叠。");
            }
            WorksheetFilters.CheckBudget(sheet);
        }
    }

    internal static WorkbookDocument OnCellChanges(WorkbookDocument before, WorkbookDocument candidate, int index,
        ImmutableDictionary<CellAddress, Cell?> values, out Dictionary<CellAddress, Cell?>? generated)
    {
        generated = null;
        var source = before.Sheets[index];
        if (source.Tables.IsEmpty) return candidate;
        var sheet = candidate.Sheets[index];
        var changed = values.Where(item => Cell.ContentChanged(source.Cells.GetValueOrDefault(item.Key), item.Value)).ToArray();
        if (changed.Length == 0) return candidate;
        var renames = new List<(WorkbookTable Before, WorkbookTable After)>();
        for (int i = 0; i < sheet.Tables.Length; i++)
        {
            var old = sheet.Tables[i];
            var table = old;
            foreach (var (address, cell) in changed)
            {
                if (address.Row != table.Range.Top || !table.Range.Contains(address)) continue;
                if (cell is null || cell.IsFormula || string.IsNullOrWhiteSpace(cell.Input))
                    throw new InvalidOperationException("结构化表格标题需要非空文字，且不能使用公式。");
                int column = address.Column - table.Range.Left;
                table = table with { Columns = table.Columns.SetItem(column, table.Columns[column] with { Title = cell.Input }) };
            }
            if (!table.HasTotalsRow)
            {
                int end = table.Range.Bottom;
                var rows = changed.Where(item => item.Value is { Input.Length: > 0 } && item.Key.Row > end &&
                    item.Key.Column >= table.Range.Left && item.Key.Column <= table.Range.Right)
                    .Select(item => item.Key.Row).Distinct().Order();
                foreach (int row in rows)
                {
                    if (row != end + 1) break;
                    var next = new CellRange(table.Range.Start, new CellAddress(row, table.Range.Right));
                    if (next.Count > DocumentValidation.MaximumCells ||
                        sheet.Merges.Any(merge => next.Intersects(merge.Range)) ||
                        sheet.Tables.Any(other => other.Id != table.Id && next.Intersects(other.Range)))
                        break;
                    end = row;
                }
                if (end != table.Range.Bottom)
                {
                    table = table with { Range = new CellRange(table.Range.Start, new CellAddress(end, table.Range.Right)) };
                    table = table with { SortState = WorksheetSorting.ForTable(table.SortState, table) };
                }
            }
            if (table == old) continue;
            sheet = sheet with { Tables = sheet.Tables.SetItem(i, table) };
            generated ??= [];
            WriteTableCells(sheet, table, old, generated);
            if (table.Columns != old.Columns) renames.Add((old, table));
        }
        if (generated is null) return candidate;
        candidate = candidate with { Sheets = candidate.Sheets.SetItem(index, sheet) };
        Validate(candidate.Sheets);
        candidate = ApplyGenerated(candidate, index, generated, checkValidation: false);
        foreach (var (old, updated) in renames)
            candidate = RewriteReferences(candidate, source, old, updated);
        return candidate;
    }

    internal static WorkbookDocument ApplyGenerated(WorkbookDocument workbook, int index,
        IReadOnlyDictionary<CellAddress, Cell?> generated, bool checkValidation)
    {
        if (generated.Count == 0) return workbook;
        var sheet = workbook.Sheets[index];
        var cells = sheet.Cells.ToBuilder();
        foreach (var (address, value) in generated)
        {
            DocumentValidation.Cell(address, value);
            if (value is null) cells.Remove(address);
            else cells[address] = value;
        }
        if (cells.Count > DocumentValidation.MaximumCells)
            throw new InvalidDataException("工作表超出单元格预算。");
        var updated = workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Cells = cells.ToImmutable() }) };
        if (checkValidation) WorksheetValidationRules.CheckEdits(updated, sheet, generated.ToImmutableDictionary());
        return updated;
    }

    internal static void WriteTableCells(Worksheet sheet, WorkbookTable table, WorkbookTable? previous, IDictionary<CellAddress, Cell?> generated)
    {
        for (int index = 0; index < table.Columns.Length; index++)
        {
            var column = table.Columns[index];
            int col = table.Range.Left + index;
            var address = new CellAddress(table.Range.Top, col);
            var heading = sheet.Cells.GetValueOrDefault(address);
            if (heading is not { ValueKind: CellValueKind.Text } || heading.Input != column.Title)
                generated[address] = new Cell(column.Title, CellValueKind.Text, heading?.Style);

            var previousColumn = previous?.Columns[index];
            if (column.CalculatedFormula is { } formula)
            {
                bool formulaChanged = formula != previousColumn?.CalculatedFormula;
                int first = formulaChanged ? table.FirstDataRow : Math.Max(table.FirstDataRow, (previous?.LastDataRow ?? table.Range.Top) + 1);
                for (int row = first; row <= table.LastDataRow; row++)
                {
                    var destination = new CellAddress(row, col);
                    var old = sheet.Cells.GetValueOrDefault(destination);
                    int delta = row - table.FirstDataRow;
                    if (old is { Input.Length: > 0 } && (row > previous?.LastDataRow ||
                        previousColumn?.CalculatedFormula is not { } oldFormula || old.Input != WorkbookReferences.Relocate(oldFormula, delta, 0)))
                        continue;
                    string translated = WorkbookReferences.Relocate(formula, delta, 0);
                    var calculated = new Cell(translated, Style: old?.Style);
                    if (calculated != old) generated[destination] = calculated;
                }
            }
            if (previous is { HasTotalsRow: true } && (!table.HasTotalsRow || previous.Range.Bottom != table.Range.Bottom))
            {
                var previousAddress = new CellAddress(previous.Range.Bottom, col);
                var existing = sheet.Cells.GetValueOrDefault(previousAddress);
                if (existing is not null && existing.Input == TotalsContent(previous, previousColumn!))
                {
                    if (previousAddress.Row <= table.LastDataRow && column.CalculatedFormula is { } newFormula)
                        generated[previousAddress] = new Cell(WorkbookReferences.Relocate(newFormula, previousAddress.Row - table.FirstDataRow, 0), Style: existing.Style);
                    else generated[previousAddress] = existing.Style is { } style ? new Cell("", Style: style) : null;
                }
            }
            if (table.HasTotalsRow)
            {
                var totalAddress = new CellAddress(table.Range.Bottom, col);
                string? text = TotalsContent(table, column);
                if (text is not null)
                {
                    var previousCell = sheet.Cells.GetValueOrDefault(totalAddress);
                    var newCell = new Cell(text, column.TotalsLabel is null ? CellValueKind.Auto : CellValueKind.Text, previousCell?.Style);
                    if (newCell != previousCell) generated[totalAddress] = newCell;
                }
                else if (previous is { HasTotalsRow: true } && previous.Range.Bottom == table.Range.Bottom &&
                    sheet.Cells.GetValueOrDefault(totalAddress) is { } existing &&
                    existing.Input == TotalsContent(previous, previousColumn!))
                {
                    generated[totalAddress] = existing.Style is { } style ? new Cell("", Style: style) : null;
                }
            }
        }
    }

    internal static string? TotalsContent(WorkbookTable table, WorkbookTableColumn column)
    {
        if (column.TotalsLabel is not null) return column.TotalsLabel;
        if (column.TotalsFormula is not null) return column.TotalsFormula;
        int code = column.TotalsFunction switch
        {
            WorkbookTableTotalsFunction.Average => 101, WorkbookTableTotalsFunction.CountNumbers => 102,
            WorkbookTableTotalsFunction.Count => 103, WorkbookTableTotalsFunction.Max => 104,
            WorkbookTableTotalsFunction.Min => 105, WorkbookTableTotalsFunction.StdDev => 107,
            WorkbookTableTotalsFunction.Sum => 109, WorkbookTableTotalsFunction.Variance => 110, _ => 0
        };
        return code == 0 ? null : $"=SUBTOTAL({code},{table.Name}[{StructuredTableSelection.Escape(column.Title)}])";
    }

    internal static CellStyle? DisplayStyle(Worksheet sheet, CellAddress address, CellStyle? original)
        => sheet.Tables.FirstOrDefault(table => table.Range.Contains(address)) is { } table
            ? DisplayStyle(table, address, original) : original;

    internal static CellStyle? DisplayStyle(WorkbookTable table, CellAddress address, CellStyle? original)
    {
        var style = table.Style ?? new WorkbookTableStyle();
        if (style.Name is null) return original;
        var (accent, tint) = style.Name switch
        {
            "TableStyleMedium4" or "TableStyleLight4" => ("#2E684F", "#E7F0E8"),
            "TableStyleMedium7" or "TableStyleLight7" => ("#99582A", "#FAEFE3"),
            "TableStyleDark1" => ("#263743", "#E9EEF1"),
            _ => ("#315D85", "#ECF3FA")
        };
        bool header = address.Row == table.Range.Top;
        bool total = table.HasTotalsRow && address.Row == table.Range.Bottom;
        bool emphasized = style.HighlightFirst && address.Column == table.Range.Left ||
            style.HighlightLast && address.Column == table.Range.Right;
        bool stripe = style.RowStripes && (address.Row - table.FirstDataRow) % 2 == 0 ||
            style.ColumnStripes && (address.Column - table.Range.Left) % 2 == 0;
        if (!header && !total && !emphasized && !stripe) return original;
        return (original ?? new CellStyle()) with
        {
            Fill = original?.Fill ?? (header ? accent : total || stripe ? tint : null),
            Color = original?.Color ?? (header ? "#FFFFFF" : total || emphasized ? accent : null),
            Bold = (original?.Bold ?? false) || header || total || emphasized
        };
    }
}
