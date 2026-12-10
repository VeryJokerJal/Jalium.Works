using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum WorksheetQuickFillStatus { NoMatch, Ready, Ambiguous, LimitReached }

/// <summary>One sampled target cell. A null After means the pattern could not fill this row.</summary>
public sealed record WorksheetQuickFillRow(CellAddress Address, string Before, string? After, string? Note, bool IsExample);

public sealed record WorksheetQuickFillCandidate(string Description, int FilledCount, int UnresolvedCount, int OverwriteCount,
    ImmutableArray<WorksheetQuickFillRow> Rows);

/// <summary>Predictions from a fixed revision. Call CreatePlan with the explicitly selected result.</summary>
public sealed class WorksheetQuickFillPreview
{
    private readonly DocumentSnapshot _snapshot;
    private readonly bool _allowOverwrite;
    private readonly ImmutableArray<ImmutableArray<WorksheetQuickFillWrite>> _writes;

    internal WorksheetQuickFillPreview(DocumentSnapshot snapshot, Guid sheetId, CellRange target, ImmutableArray<int> exampleRows,
        WorksheetQuickFillStatus status, string message, int skippedHiddenRows, int skippedExistingRows, bool allowOverwrite,
        ImmutableArray<WorksheetQuickFillCandidate> candidates = default, ImmutableArray<ImmutableArray<WorksheetQuickFillWrite>> writes = default)
    {
        _snapshot = snapshot;
        _allowOverwrite = allowOverwrite;
        _writes = writes.IsDefault ? [] : writes;
        SheetId = sheetId;
        Target = target;
        ExampleRows = exampleRows;
        Status = status;
        Message = message;
        SkippedHiddenRows = skippedHiddenRows;
        SkippedExistingRows = skippedExistingRows;
        Candidates = candidates.IsDefault ? [] : candidates;
    }

    public Guid DocumentId => _snapshot.Document.Id;
    public long Revision => _snapshot.Revision;
    public Guid SheetId { get; }
    public CellRange Target { get; }
    public ImmutableArray<int> ExampleRows { get; }
    public WorksheetQuickFillStatus Status { get; }
    public string Message { get; }
    public int SkippedHiddenRows { get; }
    public int SkippedExistingRows { get; }
    public ImmutableArray<WorksheetQuickFillCandidate> Candidates { get; }

    public WorksheetCleanupPreview CreatePlan(int candidateIndex)
    {
        if ((uint)candidateIndex >= (uint)_writes.Length) throw new ArgumentOutOfRangeException(nameof(candidateIndex));
        return WorksheetCleanup.CreateQuickFillPlan(_snapshot, SheetId, Target, _writes[candidateIndex], _allowOverwrite);
    }
}

internal readonly record struct WorksheetQuickFillWrite(CellAddress Address, string Value);

public static partial class WorksheetCleanup
{
    public const int MaximumQuickFillRows = MaximumCells;
    public const int MaximumQuickFillSourceColumns = 8;
    public const int MaximumQuickFillExamples = 32;
    private const int QuickFillMaximumCellLength = 32_767;
    private const int QuickFillMaximumCandidates = 12;
    private const int QuickFillEvaluationBudget = 2_000_000;
    private const int QuickFillOutputBudget = 16 * 1024 * 1024;

    /// <summary>
    /// Infers text transformations from existing target cells. Source columns and example rows are zero-based.
    /// Without explicit example rows, the leading consecutive visible target values serve as examples.
    /// </summary>
    public static WorksheetQuickFillPreview PreviewQuickFill(DocumentSnapshot snapshot, Guid sheetId, CellRange target,
        ImmutableArray<int> sourceColumns, ImmutableArray<int> exampleRows = default, bool allowOverwrite = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (workbook, sheet) = Resolve(snapshot, sheetId);
        ValidateRange(target);
        if (target.Left != target.Right)
            throw new ArgumentException("快速填充需要一个连续的目标列区域。", nameof(target));
        target = QuickFillColumn(target, target.Left);
        if (sourceColumns.IsDefaultOrEmpty || sourceColumns.Length > MaximumQuickFillSourceColumns ||
            sourceColumns.Distinct().Count() != sourceColumns.Length ||
            sourceColumns.Any(column => (uint)column >= CellAddress.ColumnCount || column == target.Left))
            throw new ArgumentException("请选择一至八个不同的源列，且源列不能包含目标列。", nameof(sourceColumns));

        CheckMerges(sheet, target);
        foreach (int column in sourceColumns) CheckMerges(sheet, QuickFillColumn(target, column));
        var visibility = new WorkbookCalculation(workbook).GetRowVisibility(sheetId);
        if (!visibility.IsComplete)
            throw new InvalidOperationException("当前筛选结果尚未完整计算，无法确定可填充的行。");

        int hidden = (int)target.Count - (visibility.CountBefore(target.Bottom + 1) - visibility.CountBefore(target.Top));
        int existing = 0;
        WorksheetQuickFillPreview Result(WorksheetQuickFillStatus status, string message) =>
            new(snapshot, sheetId, target, exampleRows, status, message, hidden, existing, allowOverwrite);

        if (exampleRows.IsDefaultOrEmpty)
        {
            var leading = ImmutableArray.CreateBuilder<int>();
            for (int row = target.Top; row <= target.Bottom; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!visibility.IsVisible(row)) continue;
                if (QuickFillLiteral(TargetCell(row)) is null) break;
                leading.Add(row);
                if (leading.Count > MaximumQuickFillExamples)
                {
                    exampleRows = [];
                    return Result(WorksheetQuickFillStatus.LimitReached, "开头的示例超过 32 行。请明确指定用于推断的示例行。");
                }
            }
            exampleRows = leading.ToImmutable();
        }
        else
        {
            if (exampleRows.Length > MaximumQuickFillExamples || exampleRows.Distinct().Count() != exampleRows.Length ||
                exampleRows.Any(row => row < target.Top || row > target.Bottom || !visibility.IsVisible(row) ||
                    QuickFillLiteral(TargetCell(row)) is null))
                throw new ArgumentException("示例行必须是目标区域内不同的可见行，并包含非空的常量文字或数值，最多 32 行。", nameof(exampleRows));
            exampleRows = exampleRows.Sort();
        }

        if (exampleRows.IsEmpty)
            return Result(WorksheetQuickFillStatus.NoMatch, "请先在目标列填入至少一个示例。");
        var examples = exampleRows.ToHashSet();
        var inputs = ImmutableArray.CreateBuilder<ImmutableArray<string?>>(exampleRows.Length);
        var outputs = ImmutableArray.CreateBuilder<string>(exampleRows.Length);
        var eligible = new List<QuickFillInput>();
        long inputLength = 0;
        for (int row = target.Top; row <= target.Bottom; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visibility.IsVisible(row)) continue;
            var cell = TargetCell(row);
            bool isExample = examples.Contains(row);
            if (!isExample && !allowOverwrite && cell is { Input.Length: > 0 })
            {
                existing++;
                continue;
            }
            var values = ImmutableArray.CreateBuilder<string?>(sourceColumns.Length);
            foreach (int column in sourceColumns)
            {
                string? value = QuickFillLiteral(sheet.Cells.GetValueOrDefault(new CellAddress(row, column)));
                inputLength += value?.Length ?? 0;
                values.Add(value);
            }
            inputLength += cell?.Input.Length ?? 0;
            if (inputLength > MaximumSourceBytes)
                return Result(WorksheetQuickFillStatus.LimitReached, "选区文字超出快速填充预算。请缩小选区。");
            if (isExample)
            {
                inputs.Add(values.MoveToImmutable());
                outputs.Add(QuickFillLiteral(cell)!);
            }
            else
            {
                eligible.Add(new(row, cell, values.MoveToImmutable()));
            }
        }

        if (eligible.Count == 0)
            return Result(WorksheetQuickFillStatus.NoMatch, "选区没有待填充的可见单元格。");
        var inferred = WorksheetQuickFillRules.Infer(inputs.MoveToImmutable(), outputs.MoveToImmutable(), sourceColumns, cancellationToken);
        var vectors = inferred.Exhausted ? null : PredictQuickFill(inferred.Patterns, eligible, cancellationToken);
        if (vectors is null)
            return Result(WorksheetQuickFillStatus.LimitReached, "可能结果超出预览预算。请补充能区分规则的示例，或缩小源列与目标范围。");
        if (vectors.Count == 0 || vectors.All(vector => vector.Values.All(string.IsNullOrEmpty)))
            return Result(WorksheetQuickFillStatus.NoMatch, "当前示例和源列无法为其余行推断可写入的文字。");

        var sample = QuickFillSample(vectors, eligible, exampleRows);
        var sampleDifferences = sample.Values.OfType<int>().ToDictionary(index => index, index => QuickFillDifference(vectors, index));
        var candidates = ImmutableArray.CreateBuilder<WorksheetQuickFillCandidate>(vectors.Count);
        var writes = ImmutableArray.CreateBuilder<ImmutableArray<WorksheetQuickFillWrite>>(vectors.Count);
        foreach (var vector in vectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var changes = ImmutableArray.CreateBuilder<WorksheetQuickFillWrite>();
            int unresolved = 0, overwrite = 0;
            for (int index = 0; index < eligible.Count; index++)
            {
                var input = eligible[index];
                string? value = vector.Values[index];
                if (value is null)
                {
                    unresolved++;
                    continue;
                }
                if (!ChangesCell(input.Cell, value)) continue;
                if (input.Cell is { Input.Length: > 0 }) overwrite++;
                changes.Add(new(new CellAddress(input.Row, target.Left), value));
            }

            var rows = ImmutableArray.CreateBuilder<WorksheetQuickFillRow>(sample.Count);
            foreach (var (row, sampleIndex) in sample)
            {
                if (sampleIndex is not int index)
                {
                    string example = QuickFillLiteral(TargetCell(row))!;
                    rows.Add(new(new CellAddress(row, target.Left), QuickFillSnippet(example), QuickFillSnippet(example), "示例", true));
                    continue;
                }

                var cell = eligible[index].Cell;
                string? value = vector.Values[index];
                string? note = value is null ? "无法推断" : cell is { Input.Length: > 0 } && ChangesCell(cell, value) ? "覆盖已有值" : null;
                rows.Add(new(new CellAddress(row, target.Left), cell is { IsFormula: true } && sheet.Protection is not null
                    ? "公式" : QuickFillSnippet(cell?.Input ?? ""),
                    value is null ? null : QuickFillSnippet(value, sampleDifferences[index]), note, false));
            }
            candidates.Add(new(vector.Description, changes.Count, unresolved, overwrite, rows.MoveToImmutable()));
            writes.Add(changes.ToImmutable());
        }

        var status = candidates.Count == 1 ? WorksheetQuickFillStatus.Ready : WorksheetQuickFillStatus.Ambiguous;
        string message = status == WorksheetQuickFillStatus.Ready ? "请核对推断结果后应用。" : "多个规则符合示例，但预测结果不同。请选择结果，或添加示例。";
        return new(snapshot, sheetId, target, exampleRows, status, message, hidden, existing, allowOverwrite,
            candidates.MoveToImmutable(), writes.MoveToImmutable());

        Cell? TargetCell(int row) => sheet.Cells.GetValueOrDefault(new CellAddress(row, target.Left));
    }

    internal static WorksheetCleanupPreview CreateQuickFillPlan(DocumentSnapshot snapshot, Guid sheetId, CellRange target,
        ImmutableArray<WorksheetQuickFillWrite> writes, bool allowOverwrite)
    {
        var (workbook, sheet) = Resolve(snapshot, sheetId);
        var builder = new PlanBuilder(snapshot, workbook, sheet, target.Start);
        foreach (var write in writes)
            builder.WriteField(write.Address, write.Value, WorksheetTextInference.PreserveText, source: null);
        return builder.Complete(allowOverwrite, area: target, allowTableData: true);
    }

    private static List<QuickFillVector>? PredictQuickFill(ImmutableArray<WorksheetQuickFillPattern> patterns,
        List<QuickFillInput> eligible, CancellationToken cancellationToken)
    {
        List<QuickFillVector> vectors = [];
        long evaluations = 0, retainedCharacters = 0;
        foreach (var pattern in patterns)
        {
            evaluations += eligible.Count;
            if (evaluations > QuickFillEvaluationBudget) return null;
            var values = new string?[eligible.Count];
            var hash = new HashCode();
            long length = 0;
            for (int index = 0; index < eligible.Count; index++)
            {
                if ((index & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                string? value = pattern.Apply(eligible[index].Sources);
                if (value is not { Length: > 0 and <= QuickFillMaximumCellLength }) value = null;
                values[index] = value;
                hash.Add(value, StringComparer.Ordinal);
                length += value?.Length ?? 0;
                if (length > QuickFillOutputBudget) return null;
            }
            int fingerprint = hash.ToHashCode();
            if (vectors.Any(vector => vector.Fingerprint == fingerprint && values.AsSpan().SequenceEqual(vector.Values))) continue;
            retainedCharacters += length;
            if (vectors.Count == QuickFillMaximumCandidates || retainedCharacters > QuickFillOutputBudget) return null;
            vectors.Add(new(pattern.Description, values, fingerprint));
        }
        return vectors;
    }

    private static SortedDictionary<int, int?> QuickFillSample(List<QuickFillVector> vectors, List<QuickFillInput> eligible,
        ImmutableArray<int> examples)
    {
        var sample = new SortedDictionary<int, int?>();
        foreach (int row in examples.Take(6)) sample.Add(row, null);
        if (vectors.Count > 1)
            AddRows(index => vectors.Skip(1).Any(vector => vector.Values[index] != vectors[0].Values[index]), 16);
        AddRows(index => eligible[index].Cell is { Input.Length: > 0 } &&
            vectors.Any(vector => vector.Values[index] is { } value && ChangesCell(eligible[index].Cell, value)), 6);
        AddRows(index => vectors.Any(vector => vector.Values[index] is null), 4);
        AddRows(_ => true, MaximumSample - sample.Count);
        return sample;

        void AddRows(Func<int, bool> accepts, int count)
        {
            for (int index = 0; index < eligible.Count && count > 0 && sample.Count < MaximumSample; index++)
                if (accepts(index) && sample.TryAdd(eligible[index].Row, index)) count--;
        }
    }

    private static bool ChangesCell(Cell? cell, string value) => cell is not { ValueKind: CellValueKind.Text } || cell.Input != value;

    private static CellRange QuickFillColumn(CellRange target, int column) => new(new(target.Top, column), new(target.Bottom, column));

    private static string? QuickFillLiteral(Cell? cell)
    {
        if (cell is null || cell.IsFormula || cell.ValueKind == CellValueKind.Error || cell.Input.Length == 0) return null;
        if (cell.ValueKind != CellValueKind.Auto || cell.Input[0] != '\'') return cell.Input;
        return cell.Input.Length > 1 ? cell.Input[1..] : null;
    }

    private static int QuickFillDifference(List<QuickFillVector> vectors, int index)
    {
        string? reference = vectors.Select(vector => vector.Values[index]).FirstOrDefault(value => value is not null);
        if (reference is null || vectors.Count == 1) return 0;
        int common = reference.Length;
        foreach (var vector in vectors.Skip(1))
        {
            if (vector.Values[index] is not { } value) continue;
            int limit = Math.Min(common, value.Length);
            common = 0;
            while (common < limit && reference[common] == value[common]) common++;
        }
        return common;
    }

    private static string QuickFillSnippet(string value, int difference = 0)
    {
        const int width = 160;
        if (value.Length <= width) return value;
        int first = difference < width ? 0 : Math.Min(difference - width / 4, value.Length - width);
        var elements = StringInfo.GetTextElementEnumerator(value);
        int start = 0, end = 0;
        while (elements.MoveNext())
        {
            int position = elements.ElementIndex;
            if (position > first + width) return (start > 0 ? "…" : "") + value[start..end] + "…";
            if (position <= first) start = position;
            end = position;
        }
        return (start > 0 ? "…" : "") + value[start..];
    }

    private sealed record QuickFillInput(int Row, Cell? Cell, ImmutableArray<string?> Sources);
    private sealed record QuickFillVector(string Description, string?[] Values, int Fingerprint);
}
