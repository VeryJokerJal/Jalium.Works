using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>An authored Ctrl+Shift+Enter formula and its fixed worksheet rectangle. Its formula is stored at the upper-left cell.</summary>
public sealed record WorksheetArrayFormula(Guid Id, CellRange Range)
{
    [JsonIgnore]
    public CellAddress Anchor => Range.Start;
    public ImmutableDictionary<CellAddress, FormulaValue> ImportedResults { get; init; } = ImmutableDictionary<CellAddress, FormulaValue>.Empty;
}

public sealed class WorksheetArrayEditException(CellRange range, string message) : InvalidOperationException(message)
{
    public CellRange Range { get; } = range;
}

public sealed record SetWorksheetArrayFormula(Guid SheetId, Guid ArrayId, CellRange Range, string Formula) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, ArrayId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? WorkbookLegacyArrays.Set(workbook, SheetId, ArrayId, Range, Formula)
        : throw new InvalidOperationException("当前文档不是工作簿。");
}

public sealed record DeleteWorksheetArrayFormula(Guid SheetId, Guid ArrayId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, ArrayId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? WorkbookLegacyArrays.Delete(workbook, SheetId, ArrayId)
        : throw new InvalidOperationException("当前文档不是工作簿。");
}

public sealed record SetWorkbookLegacyIntersection(bool Enabled) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];
    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? workbook.LegacyImplicitIntersection == Enabled ? workbook : workbook with { LegacyImplicitIntersection = Enabled }
        : throw new InvalidOperationException("当前文档不是工作簿。");
}

internal static class WorkbookLegacyArrays
{
    internal const int MaximumArrays = 256;
    internal const int MaximumArrayCells = 20_000;
    internal const int MaximumWorkbookArrayCells = 100_000;

    internal static WorkbookDocument Set(WorkbookDocument workbook, Guid sheetId, Guid arrayId, CellRange range, string formula)
    {
        int index = DocumentValidation.IndexOf(workbook.Sheets, candidate => candidate.Id == sheetId);
        var sheet = workbook.Sheets[index];
        if (arrayId == Guid.Empty || !IsRange(range) || formula is not { Length: > 1 and <= WorkbookNames.MaximumFormulaLength } ||
            !formula.StartsWith('=') || !WorkbookCalculation.ParsesArrayFormula(formula))
            throw new WorksheetArrayEditException(range, "请输入有效的数组公式和固定区域，单个区域最多 20,000 个单元格。");
        var previous = sheet.ArrayFormulas.FirstOrDefault(item => item.Id == arrayId);
        var anchor = sheet.Cells.GetValueOrDefault(range.Start);
        if (previous is not null && previous.Range == range && anchor?.Input == formula && previous.ImportedResults.IsEmpty)
            return workbook;

        GuardDestination(sheet, range, arrayId);
        if (sheet.Merges.Any(item => item.Range.Intersects(range)) || sheet.Tables.Any(item => item.Range.Intersects(range)) ||
            sheet.PivotTables.Any(item => item.Output.Intersects(range)))
            throw new WorksheetArrayEditException(range, "固定数组区域与合并单元格、结构化表格或数据透视表重叠。");
        var calculation = new WorkbookCalculation(workbook);
        if (calculation.Spills(sheetId).Any(item => !item.IsBlocked && item.Range is { } area && area.Intersects(range)))
            throw new WorksheetArrayEditException(range, "固定数组区域与动态溢出范围重叠。");

        foreach (var address in Addresses(range))
        {
            var cell = sheet.Cells.GetValueOrDefault(address);
            if (previous?.Range.Contains(address) != true && cell is { Input.Length: > 0 } &&
                !(address == range.Start && cell.IsFormula && cell.Input == formula))
                throw new WorksheetArrayEditException(range, $"单元格 {address} 已有内容。请选择空白区域。");
        }
        var cells = sheet.Cells.ToBuilder();
        var replacement = new WorksheetArrayFormula(arrayId, range);
        if (previous is not null && previous.Anchor != range.Start)
            RemoveAnchor(cells, previous.Anchor);
        cells[range.Start] = new Cell(formula, Style: anchor?.Style);
        var arrays = previous is null ? sheet.ArrayFormulas.Add(replacement) : sheet.ArrayFormulas.Replace(previous, replacement);
        var changed = sheet with { Cells = cells.ToImmutable(), ArrayFormulas = arrays };
        if (changed.Cells.Count > DocumentValidation.MaximumCells) throw new InvalidDataException("工作表超出单元格预算。");
        var sheets = workbook.Sheets.SetItem(index, changed);
        Validate(sheets);
        var candidate = workbook with { Sheets = sheets };
        var candidateCalculation = new WorkbookCalculation(candidate);
        var result = candidateCalculation.Value(sheetId, range.Start);
        if (result is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" or "#CYCLE!" })
            throw new WorksheetArrayEditException(range, $"固定数组返回 {result.Text}。请缩小范围或修正循环引用。");
        return candidate;
    }

    internal static WorkbookDocument Delete(WorkbookDocument workbook, Guid sheetId, Guid arrayId)
    {
        int index = DocumentValidation.IndexOf(workbook.Sheets, candidate => candidate.Id == sheetId);
        var sheet = workbook.Sheets[index];
        var array = sheet.ArrayFormulas.FirstOrDefault(candidate => candidate.Id == arrayId)
            ?? throw new InvalidDataException("找不到固定数组公式。");
        var cells = sheet.Cells.ToBuilder();
        RemoveAnchor(cells, array.Anchor);
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with
        {
            Cells = cells.ToImmutable(), ArrayFormulas = sheet.ArrayFormulas.Remove(array)
        }) };
    }

    internal static void CheckEdits(Worksheet sheet, ImmutableDictionary<CellAddress, Cell?> changes)
    {
        if (sheet.ArrayFormulas.IsEmpty) return;
        foreach (var (address, replacement) in changes)
        {
            if (replacement is { Style: not null } && !Cell.ContentChanged(sheet.Cells.GetValueOrDefault(address), replacement)) continue;
            if (sheet.ArrayFormulaAt(address) is { } array)
                throw new WorksheetArrayEditException(array.Range, $"无法单独编辑固定数组 {array.Range} 中的 {address}。请编辑或删除整个数组。");
        }
    }

    internal static void GuardDestination(Worksheet sheet, CellRange range, Guid? except = null)
    {
        if (sheet.ArrayFormulas.Any(item => item.Id != except && item.Range.Intersects(range)))
            throw new WorksheetArrayEditException(range, "此操作与现有固定数组区域重叠。");
    }

    internal static Worksheet Rebase(Worksheet sheet, WorksheetStructureChange change)
    {
        if (sheet.ArrayFormulas.IsEmpty) return sheet;
        var arrays = sheet.ArrayFormulas;
        for (int index = 0; index < arrays.Length; index++)
        {
            var array = arrays[index];
            var range = array.Range;
            int start = change.Coordinate(range.Start), end = change.Coordinate(range.End);
            if (change.Reorder is { } move && !move.IsTranslation(start, end))
                throw new WorksheetArrayEditException(range, $"无法移动固定数组 {range} 的一部分。");
            if (change.MoveCoordinate(start) is not { } first || change.MoveCoordinate(end) is not { } last || last - first != end - start)
                throw new WorksheetArrayEditException(range, $"无法插入或删除贯穿固定数组 {range} 的行列。");
            if (start == first) continue;
            var results = array.ImportedResults.ToImmutableDictionary(pair => change.At(pair.Key, change.Coordinate(pair.Key) + first - start), pair => pair.Value);
            arrays = arrays.SetItem(index, array with
            {
                Range = new(change.At(range.Start, first), change.At(range.End, last)),
                ImportedResults = results
            });
        }
        return arrays == sheet.ArrayFormulas ? sheet : sheet with { ArrayFormulas = arrays };
    }

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        var ids = sheets.Select(sheet => sheet.Id).ToHashSet();
        int count = 0, cells = 0;
        foreach (var sheet in sheets)
        {
            if (sheet.ArrayFormulas.IsDefault) throw new InvalidDataException("固定数组集合无效。");
            for (int index = 0; index < sheet.ArrayFormulas.Length; index++)
            {
                var array = sheet.ArrayFormulas[index];
                if (array is null || array.Id == Guid.Empty || !ids.Add(array.Id) || !IsRange(array.Range) ||
                    ++count > MaximumArrays || (cells += (int)array.Range.Count) > MaximumWorkbookArrayCells ||
                    sheet.Cells.GetValueOrDefault(array.Anchor) is not { IsFormula: true } ||
                    sheet.ArrayFormulas.Take(index).Any(other => other.Range.Intersects(array.Range)) ||
                    sheet.Merges.Any(item => item.Range.Intersects(array.Range)) ||
                    sheet.Tables.Any(item => item.Range.Intersects(array.Range)) ||
                    sheet.PivotTables.Any(item => item.Output.Intersects(array.Range)) ||
                    array.ImportedResults is null || array.ImportedResults.Any(pair => !array.Range.Contains(pair.Key) || !ValidCache(pair.Value)) ||
                    Addresses(array.Range).Any(address => address != array.Anchor && sheet.Cells.GetValueOrDefault(address) is { Input.Length: > 0 }))
                    throw new InvalidDataException("固定数组的公式、范围、缓存或单元格占用状态无效。");
            }
        }
    }

    internal static bool IsRange(CellRange range) => range.Start.IsValid && range.End.IsValid &&
        range.Start.Row <= range.End.Row && range.Start.Column <= range.End.Column && range.Count <= MaximumArrayCells;

    internal static IEnumerable<CellAddress> Addresses(CellRange range)
    {
        for (int row = range.Top; row <= range.Bottom; row++)
            for (int column = range.Left; column <= range.Right; column++)
                yield return new(row, column);
    }

    private static void RemoveAnchor(ImmutableDictionary<CellAddress, Cell>.Builder cells, CellAddress address)
    {
        if (cells.GetValueOrDefault(address)?.Style is { } style) cells[address] = new Cell("", Style: style);
        else cells.Remove(address);
    }

    private static bool ValidCache(FormulaValue value) => double.IsFinite(value.Number) && value.Kind switch
    {
        FormulaValueKind.Blank or FormulaValueKind.Number => value.Text is null,
        FormulaValueKind.Boolean => value.Number is 0 or 1 && value.Text is null,
        FormulaValueKind.Text => value.Text is { Length: <= 32_767 },
        FormulaValueKind.Error => value.Text is { Length: > 0 and < 32 },
        _ => false
    };
}
