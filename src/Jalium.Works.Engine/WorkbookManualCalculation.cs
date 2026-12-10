using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private FormulaInspection ReadManualResult(Worksheet sheet, CellAddress address)
    {
        if (sheet.IsChartSheet) return new(FormulaValue.Error("#REF!"), null);
        var key = (sheet.Id, address);
        SpillProjection? spill = _spillPlan is { } plan && plan.Projections.TryGetValue(key, out var projected) ? projected : null;
        var legacy = sheet.ArrayFormulas.IsEmpty ? null : LegacySlots(sheet).GetValueOrDefault(address);
        var anchor = spill?.Anchor.Address ?? legacy?.Anchor ?? address;
        var cell = sheet.Cells.GetValueOrDefault(anchor);
        if (cell is not { IsFormula: true })
            return new(cell is null ? FormulaValue.Blank : FormulaValue.FromCell(cell), null);

        var calculated = StoredResult(cell);
        FormulaValue? current = calculated?.Value;
        if (legacy is not null && anchor != address)
        {
            var row = address.Row - anchor.Row;
            var column = address.Column - anchor.Column;
            current = calculated?.Array is { } array && row < array.Rows && column < array.Columns
                ? array.Values[row * array.Columns + column] : null;
        }
        FormulaValue? imported = legacy is not null && legacy.ImportedResults.TryGetValue(address, out var original) ? original : null;
        if (anchor == address && imported is null && cell.ImportedCache is { } cache)
            imported = FormulaValue.FromCell(new(cache, cell.ImportedCacheKind ?? CellValueKind.Auto));

        if (spill is { } projection)
        {
            if (calculated is not null) current = projection.Value;
            else imported = projection.Value;
        }
        else if (_spillPlan?.Anchors.GetValueOrDefault(key) is { Spill.IsBlocked: true } blocked)
        {
            return new(blocked.Array.First, null) { NeedsRecalculation = true };
        }

        bool needsCalculation = current is not null ? calculated!.Revision != document.CalculationRevision :
            imported is null || document.CalculationRevision != 0;
        var origin = current is not null ? WorkbookFormulaResultOrigin.Calculated :
            imported is not null ? WorkbookFormulaResultOrigin.Imported : WorkbookFormulaResultOrigin.None;
        return new(AtDisplayPrecision(sheet, address, current ?? imported ?? FormulaValue.Blank), null)
        {
            NeedsRecalculation = needsCalculation || cell.FormulaResultUnverified,
            ResultOrigin = origin
        };
    }

    private static WorkbookFormulaResult? StoredResult(Cell cell) =>
        cell.CalculatedCache is { } result && result.Formula == cell.Input ? result : null;

    private SpillPlan ReadManualSpills()
    {
        var plan = new SpillPlan();
        foreach (var sheet in document.Sheets)
        {
            var arrays = sheet.Cells.Where(entry => entry.Value.IsFormula &&
                (StoredResult(entry.Value)?.Array is not null || entry.Value.ImportedArrayCache is not null));
            foreach (var (address, cell) in arrays.OrderBy(entry => entry.Key))
            {
                var calculated = StoredResult(cell);
                var array = calculated is not null ? calculated.Array : cell.ImportedArrayCache;
                if (array is null || !sheet.ArrayFormulas.IsEmpty && LegacySlots(sheet).ContainsKey(address)) continue;
                var grid = ArrayResult.Grid(array.Rows, array.Columns, array.Values.ToArray());
                plan.Anchors.Add((sheet.Id, address), ApplySpill(plan, sheet, address, grid));
            }
        }
        return plan;
    }

    internal WorkbookFormulaResult? CaptureResult(Worksheet sheet, CellAddress address, Cell cell, long revision)
    {
        var read = Inspect(sheet.Id, address);
        if (read.ImportedStaleValue.HasValue || read.Value is { Kind: FormulaValueKind.Error, Text: "#NAME?" or "#PARSE!" or "#LIMIT!" or "#CYCLE!" } ||
            (_externalLinksSeen != 0 && ExternalEvidence(_externalLinksSeen).Any(source => source.State != WorkbookExternalLinkState.Verified)))
            return null;
        WorkbookArrayResult? array = null;
        if (_spillPlan?.Anchors.GetValueOrDefault((sheet.Id, address)) is { Spill.IsBlocked: false, Array.Values: { } projected } spill)
            array = new(spill.Array.Rows, spill.Array.Columns, [.. projected]);
        else if (!sheet.ArrayFormulas.IsEmpty && LegacySlots(sheet).GetValueOrDefault(address) is { } legacy)
        {
            var values = ImmutableArray.CreateBuilder<FormulaValue>(checked((int)legacy.Range.Count));
            foreach (var position in WorkbookLegacyArrays.Addresses(legacy.Range))
                values.Add(Value(sheet.Id, position));
            array = new(legacy.Range.Bottom - legacy.Range.Top + 1, legacy.Range.Right - legacy.Range.Left + 1, values.MoveToImmutable());
        }
        var result = new WorkbookFormulaResult(cell.Input, revision, read.Value) { Array = array };
        return result.IsValid ? result : null;
    }
}
