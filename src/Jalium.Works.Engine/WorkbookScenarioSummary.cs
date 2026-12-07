using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed record WorkbookScenarioSummaryRow(WorksheetFormulaCell Cell, string Label, CellStyle? Format,
    bool IsResult, FormulaInspection Current, ImmutableArray<FormulaInspection> Values);

/// <summary>A static comparison calculated against one workbook snapshot.</summary>
public sealed class WorkbookScenarioSummary
{
    internal WorkbookScenarioSummary(string sheetName, WorkbookDateSystem dateSystem, ImmutableArray<WorksheetScenario> scenarios,
        ImmutableArray<WorkbookScenarioSummaryRow> rows)
    {
        WorksheetName = sheetName;
        DateSystem = dateSystem;
        Scenarios = scenarios;
        Rows = rows;
    }

    public string WorksheetName { get; }
    public WorkbookDateSystem DateSystem { get; }
    public ImmutableArray<WorksheetScenario> Scenarios { get; }
    public ImmutableArray<WorkbookScenarioSummaryRow> Rows { get; }
    public bool HasUnverifiedValues => Rows.Any(row => Unverified(row.Current) || row.Values.Any(Unverified));

    public static bool Unverified(FormulaInspection value) => value.NeedsRecalculation || value.ImportedStaleValue is not null;

    internal Worksheet ToWorksheet(WorkbookDocument workbook)
    {
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        var widths = ImmutableDictionary.CreateBuilder<int, double>();
        var title = new CellStyle(Bold: true, Color: "#FFFFFF", Fill: "#463589") { PointSize = 16 };
        var header = new CellStyle(Bold: true, Color: "#332259", Fill: "#EEE9FB");
        var section = new CellStyle(Bold: true, Color: "#332259", Fill: "#F3F0FA");
        Text(0, 0, "方案摘要", title);
        Text(1, 0, $"来源工作表 · {WorksheetName}", new(Color: "#685C81"));
        if (HasUnverifiedValues) Text(2, 0, "† 结果需要复算或源公式暂无法计算。", new(Color: "#9A4C20"));
        Text(3, 0, "单元格", header);
        Text(3, 1, "当前值", header);
        widths[0] = 29;
        widths[1] = 18;
        for (int i = 0; i < Scenarios.Length; i++)
        {
            Text(3, i + 2, Scenarios[i].Name, header);
            widths[i + 2] = Math.Clamp(Scenarios[i].Name.Length + 4, 17, 32);
        }

        int index = 4;
        bool inResults = false;
        Text(index++, 0, "输入格", section);
        foreach (var row in Rows)
        {
            if (row.IsResult && !inResults)
            {
                Text(index++, 0, "结果格", section);
                inResults = true;
            }
            Text(index, 0, row.Label, null);
            var style = row.Format ?? new CellStyle();
            Value(index, 1, row.Current, style with { Fill = "#F8F6FC" });
            for (int i = 0; i < row.Values.Length; i++) Value(index, i + 2, row.Values[i], style);
            index++;
        }
        return Worksheet.Create(WorksheetManagement.UnusedSheetName(workbook.Sheets, "方案摘要")) with
        {
            Cells = cells.ToImmutable(), ColumnWidths = widths.ToImmutable()
        };

        void Text(int row, int column, string text, CellStyle? style) =>
            cells[new(row, column)] = new(text, CellValueKind.Text, style);

        void Value(int row, int column, FormulaInspection read, CellStyle style)
        {
            if (Unverified(read))
                Text(row, column, $"{read.Value.Display(style, null, DateSystem)} †", style with { Color = "#9A4C20" });
            else if (read.Value.ToCell(style) is { } cell)
                cells[new(row, column)] = cell;
        }
    }
}

public static class WorkbookScenarioAnalysis
{
    public const int MaximumResultCells = 256;
    private const int MaximumComparisonValues = 8192;

    /// <summary>Compares named scenarios using isolated workbook snapshots and one calculation time.</summary>
    public static WorkbookScenarioSummary Compare(WorkbookDocument workbook, Guid worksheetId,
        ImmutableArray<Guid> scenarioIds, ImmutableArray<WorksheetFormulaCell> resultCells, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        cancellationToken.ThrowIfCancellationRequested();
        if (scenarioIds.IsDefaultOrEmpty || scenarioIds.Length > WorkbookScenarios.MaximumScenarios ||
            scenarioIds.Distinct().Count() != scenarioIds.Length || resultCells.IsDefault ||
            resultCells.Length > MaximumResultCells || resultCells.Distinct().Count() != resultCells.Length)
            throw new ArgumentException("请选择不同的命名方案和至多 256 个结果格。");

        int sheetIndex = WorksheetManagement.Index(workbook, worksheetId);
        var source = workbook.Sheets[sheetIndex];
        var scenarios = scenarioIds.Select(id => WorkbookScenarios.Find(source, id)).ToImmutableArray();
        var inputs = scenarios.SelectMany(item => item.Inputs.Where(input => !input.Deleted)).Select(input => input.Address)
            .Distinct().Order().Select(address => new WorksheetFormulaCell(worksheetId, address)).ToImmutableArray();
        if ((inputs.Length + resultCells.Length) * (scenarios.Length + 1L) > MaximumComparisonValues)
            throw new InvalidOperationException("方案与单元格组合过多。请选择较少的方案或结果格。");

        var sheetMap = workbook.Sheets.ToDictionary(sheet => sheet.Id);
        var targets = inputs.AddRange(resultCells);
        foreach (var target in targets)
            if (!target.Address.IsValid || !sheetMap.TryGetValue(target.SheetId, out var sheet) || sheet.IsChartSheet)
                throw new ArgumentException("方案摘要引用了无效的工作表单元格。", nameof(resultCells));

        var clock = TimeProvider.System;
        var sampledTime = clock.GetLocalNow().DateTime;
        var current = Calculate(workbook);
        var variants = ImmutableArray.CreateBuilder<ImmutableArray<FormulaInspection>>(scenarios.Length);
        var unprotected = source.Protection is null ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(sheetIndex, source with { Protection = null }) };
        foreach (var scenario in scenarios)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The regular cell edit machinery still guards merges, spills, arrays and table output boundaries.
            var candidate = WorkbookScenarios.InputEdit(source, scenario).ApplyTo(unprotected, new List<WorksheetValidationIssue>());
            variants.Add(Calculate(candidate));
        }

        var rows = ImmutableArray.CreateBuilder<WorkbookScenarioSummaryRow>(targets.Length);
        for (int index = 0; index < targets.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = targets[index];
            var sheet = sheetMap[target.SheetId];
            var style = sheet.Cells.GetValueOrDefault(target.Address)?.Style;
            var format = style is null ? null : new CellStyle(NumberFormat: style.NumberFormat)
            {
                NumberFormatCode = style.NumberFormatCode, BuiltInNumberFormatId = style.BuiltInNumberFormatId
            };
            rows.Add(new(target, target.SheetId == worksheetId ? target.Address.ToString() : $"{sheet.Name}!{target.Address}",
                format, index >= inputs.Length, current[index], [.. variants.Select(values => values[index])]));
        }
        return new(source.Name, workbook.DateSystem, scenarios, rows.MoveToImmutable());

        ImmutableArray<FormulaInspection> Calculate(WorkbookDocument candidate)
        {
            var calculation = new WorkbookCalculation(candidate, clock, cancellationToken, sampledTime);
            calculation.ScopeDataTableRecalculation(null, keepSaved: candidate.CalculationMode != WorkbookCalculationMode.Automatic);
            var results = ImmutableArray.CreateBuilder<FormulaInspection>(targets.Length);
            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(calculation.Inspect(target.SheetId, target.Address));
            }
            return results.MoveToImmutable();
        }
    }
}
