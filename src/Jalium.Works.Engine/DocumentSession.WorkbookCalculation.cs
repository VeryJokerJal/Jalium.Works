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
        var snapshot = Snapshot;
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (mode == workbook.CalculationMode)
            return new(snapshot.Revision, false, []);
        if (worksheetId is { } sheet && !workbook.Sheets.Any(item => item.Id == sheet && !item.IsChartSheet))
            throw new ArgumentException("重算需要有效的工作表。", nameof(worksheetId));

        var updated = mode is null or WorkbookCalculationMode.Manual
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
        foreach (int index in targets)
        foreach (var cell in sheets[index].Cells.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cell.IsFormula) total++;
        }

        long revision = mode == WorkbookCalculationMode.Manual ? checked(workbook.CalculationRevision + 1) : workbook.CalculationRevision;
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

        WorkbookCalculation CreateEvaluator() => new(workbook, timeProvider, cancellationToken, sampledTime);

        void CaptureSheet(int index, WorkbookCalculation calculation)
        {
            var sheet = sheets[index];
            var cells = sheet.Cells.ToBuilder();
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
                int count = Interlocked.Increment(ref completed);
                if (progress is not null && (count == total || count % 64 == 0))
                    lock (progressGate)
                    {
                        if (count <= reported) continue;
                        reported = count;
                        progress.Report(new(count, total));
                    }
            }
            var captured = cells.ToImmutable();
            if (!ReferenceEquals(captured, sheet.Cells))
                sheets[index] = sheet with { Cells = captured };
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
