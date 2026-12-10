using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private readonly Dictionary<(Guid Sheet, CellAddress Anchor), (ArrayResult Array, uint ExternalLinks)> _legacyArrayResults = [];
    private readonly Dictionary<Guid, Dictionary<CellAddress, WorksheetArrayFormula>> _legacySlots = [];

    internal static bool ParsesArrayFormula(string formula) => ReadAuditExpression(formula) is not null;

    public ImmutableArray<CellAddress> LegacyArrayDestinations(Guid sheetId)
    {
        lock (_gate)
        {
            if (!_sheets.TryGetValue(sheetId, out var sheet) || sheet.ArrayFormulas.IsEmpty) return [];
            return [.. LegacySlots(sheet).Where(pair => pair.Key != pair.Value.Anchor).Select(pair => pair.Key).Order()];
        }
    }

    public ImmutableArray<CellAddress> CalculatedDestinations(Guid sheetId) =>
        [.. SpillDestinations(sheetId).Concat(LegacyArrayDestinations(sheetId))
            .Concat(_sheets.TryGetValue(sheetId, out var sheet)
                ? sheet.DataTables.SelectMany(table => WorkbookLegacyArrays.Addresses(table.Output)) : []).Order()];

    public bool IsCalculatedDestination(Guid sheetId, CellAddress address) =>
        IsSpillDestination(sheetId, address) || _sheets.TryGetValue(sheetId, out var sheet) &&
            (sheet.DataTableAt(address) is not null || sheet.ArrayFormulaAt(address) is { } legacy && address != legacy.Anchor);

    private Dictionary<CellAddress, WorksheetArrayFormula> LegacySlots(Worksheet sheet)
    {
        if (_legacySlots.TryGetValue(sheet.Id, out var slots)) return slots;
        slots = [];
        foreach (var formula in sheet.ArrayFormulas)
            foreach (var address in WorkbookLegacyArrays.Addresses(formula.Range))
                slots.Add(address, formula);
        _legacySlots.Add(sheet.Id, slots);
        return slots;
    }

    private FormulaValue EvaluateLegacyArray(Worksheet sheet, WorksheetArrayFormula array, CellAddress address)
    {
        var key = (sheet.Id, array.Anchor);
        _trace?.AddCell(key);
        if (_evaluating.Contains(key))
        {
            _auditRecorder?.RecordCycle(sheet.Id, array.Anchor);
            return FormulaValue.Error("#CYCLE!");
        }
        if (!_legacyArrayResults.TryGetValue(key, out var cached))
        {
            var stored = sheet.Cells.GetValueOrDefault(array.Anchor);
            if (stored is not { IsFormula: true }) return FormulaValue.Error("#REF!");
            _evaluating.Add(key);
            _evaluatedFormulas++;
            var audit = _auditRecorder;
            audit?.Enter(sheet.Id, array.Anchor, WorksheetProtectionPolicy.CanShowFormula(sheet, array.Anchor));
            uint externalBefore = _externalLinksSeen;
            _externalLinksSeen = 0;
            try
            {
                var expression = ReadAuditExpression(stored.Input);
                var result = expression is null ? ArrayResult.Failure("#PARSE!")
                    : expression.EvaluateArray(new Evaluation(this, sheet, array.Anchor, stored.Input, fixedArray: true));
                cached = (result, _externalLinksSeen);
                if (result.First is not { Kind: FormulaValueKind.Error, Text: "#LIMIT!" or "#CYCLE!" })
                    _legacyArrayResults[key] = cached;
            }
            finally
            {
                _externalLinksSeen |= externalBefore;
                audit?.Leave();
                _evaluating.Remove(key);
            }
        }
        var (arrayResult, externalLinks) = cached;
        RememberExternal(externalLinks);
        int row = address.Row - array.Range.Top, column = address.Column - array.Range.Left;
        var value = arrayResult.Values is null && arrayResult.First.Kind == FormulaValueKind.Error ? arrayResult.First
            : row < arrayResult.Rows && column < arrayResult.Columns ? arrayResult.At(row, column) : FormulaValue.Error("#N/A");
        value = AtDisplayPrecision(sheet, address, value);
        _auditRecorder?.RecordError(sheet.Id, address, value);
        return value;
    }

    private sealed partial class Evaluation
    {
        internal bool FixedArray => fixedArray;
        internal FormulaValue ScalarReference(CellArea area) =>
            area.Range.Count == 1 ? area.At(this, 0, 0) :
                !fixedArray && book.SourceWorkbook.LegacyImplicitIntersection ? Intersect(area) : FormulaValue.Error("#VALUE!");

        internal FormulaValue Intersect(CellArea area)
        {
            if (area.Range.Count == 1) return area.At(this, 0, 0);
            if (address is not { } location) return FormulaValue.Error("#VALUE!");
            int row = area.Rows == 1 ? 0 : location.Row - area.Range.Top;
            int column = area.Columns == 1 ? 0 : location.Column - area.Range.Left;
            return row >= 0 && row < area.Rows && column >= 0 && column < area.Columns
                ? area.At(this, row, column) : FormulaValue.Error("#VALUE!");
        }
    }
}
