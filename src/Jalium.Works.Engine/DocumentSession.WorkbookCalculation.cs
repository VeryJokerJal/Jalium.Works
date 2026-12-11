using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public readonly record struct WorkbookRecalculationProgress(int Completed, int Total);

public sealed partial class DocumentSession
{
    /// <summary>Changes the calculation policy. Entering manual mode captures the current formula results.</summary>
    public Task<EditResult> SetWorkbookCalculationModeAsync(WorkbookCalculationMode mode,
        CancellationToken cancellationToken = default, IProgress<WorkbookRecalculationProgress>? progress = null,
        TimeProvider? timeProvider = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        return UpdateCalculationAsync(mode, null, progress, timeProvider ?? TimeProvider.System, cancellationToken);
    }

    /// <summary>Recalculates the workbook, or refreshes saved results on the specified worksheet.</summary>
    public Task<EditResult> RecalculateWorkbookAsync(Guid? worksheetId = null, CancellationToken cancellationToken = default,
        IProgress<WorkbookRecalculationProgress>? progress = null, TimeProvider? timeProvider = null) =>
        UpdateCalculationAsync(null, worksheetId, progress, timeProvider ?? TimeProvider.System, cancellationToken);

    private async Task<EditResult> UpdateCalculationAsync(WorkbookCalculationMode? mode, Guid? worksheetId,
        IProgress<WorkbookRecalculationProgress>? progress, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActive();
        var snapshot = Snapshot;
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (mode == workbook.CalculationMode)
            return new(snapshot.Revision, false, []);
        if (worksheetId is { } sheet && !workbook.Sheets.Any(item => item.Id == sheet && !item.IsChartSheet))
            throw new ArgumentException("重算需要有效的工作表。", nameof(worksheetId));

        bool freezeTables = mode == WorkbookCalculationMode.AutomaticExceptDataTables &&
            workbook.CalculationMode == WorkbookCalculationMode.Automatic && workbook.Sheets.Any(sheet => !sheet.DataTables.IsEmpty);
        var updated = mode is null or WorkbookCalculationMode.Manual || freezeTables
            ? await Task.Run(() => CaptureCalculation(workbook, mode, worksheetId, progress, timeProvider, cancellationToken),
                cancellationToken)
            : workbook with { CalculationMode = mode.Value };
        cancellationToken.ThrowIfCancellationRequested();
        if (ReferenceEquals(updated, workbook))
        {
            if (Snapshot.Revision != snapshot.Revision)
                throw new EditConflictException("文档版本已变化，请基于当前版本重试。");
            return new(snapshot.Revision, false, []);
        }
        return Execute(EditCommand.Create(snapshot, new ApplyWorkbookCalculation(updated), origin: "Calculation"));
    }

    private static WorkbookDocument CaptureCalculation(WorkbookDocument workbook, WorkbookCalculationMode? mode,
        Guid? worksheetId, IProgress<WorkbookRecalculationProgress>? progress, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var sheets = workbook.Sheets.ToArray();
        var targets = Enumerable.Range(0, sheets.Length)
            .Where(index => !sheets[index].IsChartSheet && (worksheetId is null || worksheetId == sheets[index].Id)).ToArray();
        int total = 0;
        bool keepSavedTables = mode == WorkbookCalculationMode.Manual &&
            workbook.CalculationMode == WorkbookCalculationMode.AutomaticExceptDataTables;
        foreach (int index in targets)
        {
            foreach (var cell in sheets[index].Cells.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (cell.IsFormula) total++;
            }
            if (!keepSavedTables) total += sheets[index].DataTables.Sum(table => (int)table.Output.Count);
        }

        long revision = workbook.CalculationRevision;
        int completed = 0, reported = 0;
        progress?.Report(new(0, total));
        DateTime sampledTime = timeProvider.GetLocalNow().DateTime;
        object progressGate = new();
        if (total >= 128 && targets.Length > 1 && Environment.ProcessorCount > 1 &&
            WorkbookCalculation.CanEvaluateWorksheetsInParallel(workbook))
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount), CancellationToken = cancellationToken };
            Parallel.ForEach(targets, options, CreateEvaluator, (index, _, calculation) =>
            {
                CaptureSheet(index, calculation);
                return calculation;
            }, _ => { });
        }
        else
        {
            var calculation = CreateEvaluator();
            foreach (int index in targets) CaptureSheet(index, calculation);
        }
        if (mode is null && sheets.AsSpan().SequenceEqual(workbook.Sheets.AsSpan()))
            return workbook;
        return workbook with
        {
            Sheets = [.. sheets],
            CalculationMode = mode ?? workbook.CalculationMode,
            CalculationRevision = revision
        };

        WorkbookCalculation CreateEvaluator()
        {
            var calculation = new WorkbookCalculation(workbook, timeProvider, cancellationToken, sampledTime);
            calculation.ScopeDataTableRecalculation(worksheetId, keepSavedTables);
            return calculation;
        }

        void CaptureSheet(int index, WorkbookCalculation calculation)
        {
            var sheet = sheets[index];
            var cells = sheet.Cells.ToBuilder();
            var tables = sheet.DataTables;
            int projected = 0;
            foreach (var (address, cell) in sheet.Cells.OrderBy(item => item.Key))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!cell.IsFormula) continue;
                var result = calculation.CaptureResult(sheet, address, cell, revision);
                int size = (result ?? cell.CalculatedCache)?.Array?.Values.Length ?? 0;
                if (size > DocumentValidation.MaximumCells - projected)
                    throw new InvalidDataException("重算结果超出工作表缓存预算。");
                projected += size;
                if (result is not null)
                    cells[address] = cell with { CalculatedCache = result, FormulaResultUnverified = false };
                else if (mode == WorkbookCalculationMode.Manual || workbook.CalculationMode == WorkbookCalculationMode.Manual)
                    cells[address] = cell with { FormulaResultUnverified = true };
                Report(1);
            }
            if (!keepSavedTables)
                for (int tableIndex = 0; tableIndex < tables.Length; tableIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var table = tables[tableIndex];
                    var result = calculation.CaptureDataTable(sheet, table, revision);
                    if (result != table) tables = tables.SetItem(tableIndex, result);
                    Report((int)table.Output.Count);
                }
            var captured = cells.ToImmutable();
            if (!ReferenceEquals(captured, sheet.Cells) || tables != sheet.DataTables)
                sheets[index] = sheet with { Cells = captured, DataTables = tables };
        }

        void Report(int count)
        {
            int current = Interlocked.Add(ref completed, count);
            if (progress is not null && (current == total || current / 64 != (current - count) / 64))
                lock (progressGate)
                {
                    if (current <= reported) return;
                    reported = current;
                    progress.Report(new(current, total));
                }
        }
    }
}

internal sealed record ApplyWorkbookCalculation(WorkbookDocument Workbook) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [Workbook.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument previous || previous.Id != Workbook.Id)
            throw new InvalidOperationException("重算结果属于其他工作簿。");
        WorkbookCellEdits.KeepStructuralBase(previous, Workbook);
        return Workbook;
    }
}
