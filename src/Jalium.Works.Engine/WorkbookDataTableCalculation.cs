using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private Dictionary<Guid, ImmutableArray<FormulaInspection>>? _calculatedDataTables;
    private HashSet<Guid>? _activeDataTables;
    private WorkbookCalculation? _dataTableBaseline;
    private Guid? _dataTableRecalculationSheet;
    private bool _keepSavedDataTables;

    private bool UseSavedDataTableResults(Guid sheetId) =>
        document.CalculationMode != WorkbookCalculationMode.Automatic &&
        (!_forceRecalculation || _keepSavedDataTables ||
            _dataTableRecalculationSheet is { } scope && scope != sheetId);

    private FormulaInspection InspectDataTableCell(Worksheet sheet, WorksheetDataTable table, CellAddress address)
    {
        if (_dataTableBaseline is { } baseline)
            return baseline.InspectDataTableCell(baseline._sheets[sheet.Id], table, address);

        int index = table.ResultIndex(address);
        if (UseSavedDataTableResults(sheet.Id))
        {
            if (table.CalculatedResults is { } result)
                return new(AtDisplayPrecision(sheet, address, result.Values[index]), null)
                {
                    ResultOrigin = WorkbookFormulaResultOrigin.Calculated,
                    NeedsRecalculation = result.Revision != document.CalculationRevision || table.ResultsUnverified
                };
            var imported = OriginalValue(table, index);
            return new(AtDisplayPrecision(sheet, address, imported ?? FormulaValue.Blank), null)
            {
                ResultOrigin = imported.HasValue ? WorkbookFormulaResultOrigin.Imported : WorkbookFormulaResultOrigin.None,
                NeedsRecalculation = !imported.HasValue || table.ResultsUnverified || document.CalculationRevision != 0
            };
        }
        if (_activeDataTables?.Contains(table.Id) == true)
            return UnverifiedTableValue(table, index, FormulaValue.Error("#CYCLE!"));
        return DataTableResults(sheet, table)[index];
    }

    internal void ScopeDataTableRecalculation(Guid? sheetId, bool keepSaved)
    {
        _dataTableRecalculationSheet = sheetId;
        _keepSavedDataTables = keepSaved;
    }

    internal WorksheetDataTable CaptureDataTable(Worksheet sheet, WorksheetDataTable table, long revision)
    {
        lock (_gate)
        {
            EnsureSpillPlan();
            var results = DataTableResults(sheet, table);
            if (results.Any(result => result.NeedsRecalculation))
                return table with { ResultsUnverified = true };
            var values = results.Select(result => result.Value).ToImmutableArray();
            if (!values.All(WorkbookFormulaResult.ValidValue)) return table with { ResultsUnverified = true };
            if (table.CalculatedResults is { } existing && existing.Revision == revision &&
                existing.Values.AsSpan().SequenceEqual(values.AsSpan()) && !table.ResultsUnverified) return table;
            return table with { CalculatedResults = new(revision, values), ResultsUnverified = false };
        }
    }

    private ImmutableArray<FormulaInspection> DataTableResults(Worksheet sheet, WorksheetDataTable table)
    {
        var results = _calculatedDataTables ??= [];
        if (results.TryGetValue(table.Id, out var cached)) return cached;
        var active = _activeDataTables ??= [];
        active.Add(table.Id);
        int budgetBefore = _remaining;
        uint externalBefore = _externalLinksSeen;
        try { return results[table.Id] = CalculateDataTable(sheet, table); }
        finally
        {
            active.Remove(table.Id);
            _remaining = budgetBefore;
            _externalLinksSeen = externalBefore;
        }
    }

    private ImmutableArray<FormulaInspection> CalculateDataTable(Worksheet sheet, WorksheetDataTable table)
    {
        var area = table.Output;
        int rows = area.Bottom - area.Top + 1, columns = area.Right - area.Left + 1;
        var values = new FormulaInspection[rows * columns];
        int rowScenarios = table.ColumnInput.HasValue ? rows : 1;
        int columnScenarios = table.RowInput.HasValue ? columns : 1;
        var down = new FormulaValue[rowScenarios];
        var across = new FormulaValue[columnScenarios];
        int remainingWork = EvaluationBudget * 4;
        var spillCandidates = Candidates(document);
        if (table.ColumnInput.HasValue)
            for (int row = 0; row < rows; row++) down[row] = HeaderValue(new(area.Top + row, table.Range.Left));
        if (table.RowInput.HasValue)
            for (int column = 0; column < columns; column++) across[column] = HeaderValue(new(table.Range.Top, area.Left + column));

        int rowsPerScenario = rows / rowScenarios, columnsPerScenario = columns / columnScenarios;
        int sheetIndex = document.Sheets.IndexOf(sheet);
        for (int r = 0; r < rowScenarios; r++)
        for (int c = 0; c < columnScenarios; c++)
        {
            _calculationCancellation.ThrowIfCancellationRequested();
            FormulaValue? error = down[r].Kind == FormulaValueKind.Error ? down[r] :
                across[c].Kind == FormulaValueKind.Error ? across[c] : null;
            if (remainingWork <= 0) error = FormulaValue.Error("#LIMIT!");
            WorkbookCalculation? scenario = null;
            if (error is null)
            {
                var cells = sheet.Cells;
                if (table.RowInput is { } rowInput) cells = Substitute(sheet, cells, rowInput, across[c]);
                if (table.ColumnInput is { } columnInput) cells = Substitute(sheet, cells, columnInput, down[r]);
                var simulated = document with { Sheets = document.Sheets.SetItem(sheetIndex, sheet with { Cells = cells }) };
                scenario = new WorkbookCalculation(simulated, _timeProvider, _calculationCancellation, _evaluationTime)
                {
                    _dataTableBaseline = this,
                    _scenarioSpillCandidates = spillCandidates
                };
                remainingWork -= Math.Max(1, document.Sheets.Length + document.DefinedNames.Length);
            }
            for (int row = r * rowsPerScenario; row < (r + 1) * rowsPerScenario; row++)
            for (int column = c * columnsPerScenario; column < (c + 1) * columnsPerScenario; column++)
            {
                _calculationCancellation.ThrowIfCancellationRequested();
                int index = row * columns + column;
                if (error.HasValue || remainingWork <= 0)
                {
                    var failure = error ?? FormulaValue.Error("#LIMIT!");
                    values[index] = IsUnverified(failure) ? UnverifiedTableValue(table, index, failure) : VerifiedTableValue(failure);
                    continue;
                }
                var formula = table.RowInput.HasValue && table.ColumnInput.HasValue ? table.Range.Start :
                    table.RowInput.HasValue ? new(area.Top + row, table.Range.Left) : new(table.Range.Top, area.Left + column);
                var inspection = scenario!.Inspect(sheet.Id, formula);
                remainingWork -= Math.Max(1, EvaluationBudget - scenario._remaining);
                bool unverified = inspection.NeedsRecalculation || IsUnverified(inspection.Value) ||
                    scenario._externalLinksSeen != 0 && scenario.ExternalEvidence(scenario._externalLinksSeen)
                        .Any(link => link.State != WorkbookExternalLinkState.Verified);
                var output = new CellAddress(area.Top + row, area.Left + column);
                var presented = AtDisplayPrecision(sheet, output, inspection.Value);
                values[index] = unverified
                    ? UnverifiedTableValue(table, index, presented) : VerifiedTableValue(presented);
            }
        }
        return [.. values];

        FormulaValue HeaderValue(CellAddress address)
        {
            _calculationCancellation.ThrowIfCancellationRequested();
            if (remainingWork <= 0) return FormulaValue.Error("#LIMIT!");
            _remaining = Math.Min(EvaluationBudget, remainingWork);
            int budget = _remaining;
            var value = EvaluateCell(sheet, address);
            remainingWork -= Math.Max(1, budget - _remaining);
            return value;
        }
    }

    private ImmutableDictionary<CellAddress, Cell> Substitute(Worksheet sheet, ImmutableDictionary<CellAddress, Cell> cells,
        CellAddress input, FormulaValue value)
    {
        var substituted = value.ToCell(cells.GetValueOrDefault(input)?.Style);
        if (document.PrecisionAsDisplayed) substituted = WorkbookDisplayPrecision.RoundConstant(sheet, input, substituted);
        return substituted is null ? cells.Remove(input) : cells.SetItem(input, substituted);
    }

    private static bool IsUnverified(FormulaValue value) =>
        value is { Kind: FormulaValueKind.Error, Text: "#NAME?" or "#PARSE!" or "#LIMIT!" or "#CYCLE!" };

    private static FormulaValue? OriginalValue(WorksheetDataTable table, int index) =>
        table.ImportedResults.IsDefault ? null : table.ImportedResults[index];

    private static FormulaInspection UnverifiedTableValue(WorksheetDataTable table, int index, FormulaValue value)
    {
        var imported = OriginalValue(table, index);
        return new(value, imported) { NeedsRecalculation = true,
            ResultOrigin = imported.HasValue ? WorkbookFormulaResultOrigin.Imported : WorkbookFormulaResultOrigin.None };
    }

    private static FormulaInspection VerifiedTableValue(FormulaValue value) =>
        new(value, null) { ResultOrigin = WorkbookFormulaResultOrigin.Calculated };
}
