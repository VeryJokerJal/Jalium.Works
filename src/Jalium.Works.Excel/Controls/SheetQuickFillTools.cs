using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private void QuickFillShortcut(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.E || e.KeyboardModifiers != ModifierKeys.Control ||
            sender is not CellGrid { HasPendingEditorInput: false } grid || ActiveSheet is null) return;
        e.Handled = true;
        _tools.Cleanup.ShowQuickFill(grid, preview: true);
    }

    private sealed partial class CleanupTools
    {
        private const int QuickFillMode = 6;
        private readonly record struct QuickFillSelection(CellRange Target, ImmutableArray<int> Sources);
        private string _quickFillTarget = "", _quickFillColumns = "", _quickFillExampleRows = "";
        private bool _quickFillOverwrite, _quickFillConfirmed;
        private WorksheetQuickFillPreview? _quickFill;
        private int _quickFillCandidateIndex = -1;
        private ImmutableArray<QuickFillChoice> _quickFillChoices = [];
        private ImmutableArray<QuickFillSample> _quickFillSamples = [];

        public WorksCommand OpenQuickFill { get; }
        public bool QuickFillActive => IsOpen && Mode == QuickFillMode;
        public Visibility QuickFillVisibility => UiState.Visible(Mode == QuickFillMode);
        public string ApplyLabel => Mode == QuickFillMode ? "应用填充" : "应用整理";
        public string CancelLabel => Mode == QuickFillMode ? "取消分析" : "取消文件操作";
        public Visibility QuickFillResultsVisibility => UiState.Visible(_quickFill is not null);
        public Visibility QuickFillChoicesVisibility => UiState.Visible(!_quickFillChoices.IsEmpty);
        public Visibility QuickFillSamplesVisibility => UiState.Visible(!_quickFillSamples.IsEmpty);
        public Visibility QuickFillConfirmVisibility => UiState.Visible(QuickFillOverwrite &&
            SelectedQuickFillCandidate is { OverwriteCount: > 0 } && _plan is { CanApply: true } && _owner.CanEdit);
        public Visibility QuickFillExamplesVisibility => UiState.Visible(_quickFill is { ExampleRows.IsDefaultOrEmpty: false });
        public string QuickFillExamplesUsed => _quickFill is { ExampleRows.IsDefaultOrEmpty: false } result
            ? $"使用样例行 {FormatRows(result.ExampleRows)}" : "";
        public ImmutableArray<QuickFillChoice> QuickFillChoices => _quickFillChoices;
        public ImmutableArray<QuickFillSample> QuickFillSamples => _quickFillSamples;
        public string QuickFillSampleTitle => QuickFillCandidateIndex < 0 ? "规则结果不同的行" : "结果样本";
        public bool QuickFillHasConfirmation => SelectedQuickFillCandidate is not { OverwriteCount: > 0 } || QuickFillConfirmed;

        private WorksheetQuickFillCandidate? SelectedQuickFillCandidate =>
            _quickFill is { } result && (uint)_quickFillCandidateIndex < (uint)result.Candidates.Length
                ? result.Candidates[_quickFillCandidateIndex] : null;

        public string QuickFillTarget
        {
            get => _quickFillTarget;
            set { if (Set(ref _quickFillTarget, value)) ResetPreview(); }
        }

        public string QuickFillColumns
        {
            get => _quickFillColumns;
            set { if (Set(ref _quickFillColumns, value)) ResetPreview(); }
        }

        public string QuickFillExampleRows
        {
            get => _quickFillExampleRows;
            set { if (Set(ref _quickFillExampleRows, value)) ResetPreview(); }
        }

        public bool QuickFillOverwrite
        {
            get => _quickFillOverwrite;
            set { if (Set(ref _quickFillOverwrite, value)) ResetPreview(); }
        }

        public bool QuickFillConfirmed
        {
            get => _quickFillConfirmed;
            set { if (Set(ref _quickFillConfirmed, value)) Apply.Requery(); }
        }

        public int QuickFillCandidateIndex
        {
            get => _quickFillCandidateIndex;
            set
            {
                if (value < -1 || value >= _quickFillChoices.Length || !Set(ref _quickFillCandidateIndex, value)) return;
                ReviewQuickFillCandidate();
            }
        }

        internal void ShowQuickFill(CellGrid? grid, bool preview)
        {
            if (_owner.ActiveSheet is null || !_owner.TryCommitPendingInput()) return;
            bool alreadyInMode = Mode == QuickFillMode;
            if (!IsOpen) TogglePanel();
            Mode = QuickFillMode;
            if (alreadyInMode || grid is not null && !ReferenceEquals(grid, _owner._grid)) LoadQuickFillSelection(grid ?? _owner._grid);
            if (preview && QuickFillTarget.Length != 0 && QuickFillColumns.Length != 0) BuildPreview();
        }

        private void LoadQuickFillSelection(CellGrid? grid)
        {
            ResetPreview();
            if (grid is null || _owner.ActiveSheet is not { } sheet) return;
            if (grid.HasMultipleAreas)
            {
                QuickFillTarget = QuickFillColumns = QuickFillExampleRows = "";
                Status = "请选择一块连续区域，或填写目标区域和源列。";
                return;
            }

            if (grid.Selection.Right - grid.Selection.Left > WorksheetCleanup.MaximumQuickFillSourceColumns)
            {
                QuickFillTarget = QuickFillColumns = QuickFillExampleRows = "";
                Status = $"源列最多可选择 {WorksheetCleanup.MaximumQuickFillSourceColumns} 列。请缩小选区或手动填写。";
                return;
            }

            var selection = SuggestedQuickFillSelection(sheet, grid.Selection, grid.Anchor);
            QuickFillTarget = selection.Target.ToString();
            QuickFillColumns = string.Join(",", selection.Sources.Select(CellAddress.ColumnLabel));
            QuickFillExampleRows = "";
            QuickFillOverwrite = false;
        }

        private static QuickFillSelection SuggestedQuickFillSelection(Worksheet sheet, CellRange range, CellAddress anchor)
        {
            int target = range.Right;
            var sources = range.Left != target
                ? Enumerable.Range(range.Left, target - range.Left).ToImmutableArray()
                : ImmutableArray.Create(AdjacentSourceColumn(sheet, anchor.Row, target));
            int top = range.Top, bottom = range.Bottom;
            if (top == bottom || top == 0 && bottom == CellAddress.RowCount - 1)
            {
                int row = anchor.Row;
                top = bottom = row;
                if (AnySourceAt(row))
                {
                    // An example in the active cell is the natural start. From a blank cell,
                    // include the preceding contiguous examples in the same data block.
                    if (!HasInput(row, target))
                        while (top > 0 && bottom - top + 1 < WorksheetCleanup.MaximumQuickFillRows &&
                            AnySourceAt(top - 1) && HasInput(top - 1, target)) top--;
                    while (bottom + 1 < CellAddress.RowCount && bottom - top + 1 < WorksheetCleanup.MaximumQuickFillRows &&
                        AnySourceAt(bottom + 1)) bottom++;
                }
            }
            return new(new(new(top, target), new(bottom, target)), sources);

            bool AnySourceAt(int row)
            {
                foreach (int column in sources)
                    if (HasInput(row, column)) return true;
                return false;
            }

            bool HasInput(int row, int column) => sheet.Cells.TryGetValue(new(row, column), out var cell) &&
                !string.IsNullOrEmpty(cell.Input);
        }

        private static int AdjacentSourceColumn(Worksheet sheet, int row, int target)
        {
            int left = target - 1, right = target + 1;
            if (left < 0) return right;
            if (right == CellAddress.ColumnCount || HasNearbyInput(left)) return left;
            return HasNearbyInput(right) ? right : left;

            bool HasNearbyInput(int column) => HasInput(row, column) ||
                row > 0 && HasInput(row - 1, column) || row + 1 < CellAddress.RowCount && HasInput(row + 1, column);
            bool HasInput(int dataRow, int column) => sheet.Cells.TryGetValue(new(dataRow, column), out var cell) &&
                !string.IsNullOrEmpty(cell.Input);
        }

        private async Task BuildQuickFillPreviewAsync()
        {
            ResetPreview();
            if (_owner.Session is not { } session || _owner.ActiveSheet is not { } sheet || !_owner.TryCommitPendingInput()) return;
            var snapshot = session.Snapshot;
            if (!TryParseCleanupRange(QuickFillTarget, out var target) || target.Left != target.Right)
            {
                Status = "目标区域需要位于同一列，例如 C2:C30。";
                return;
            }

            ImmutableArray<int> sourceColumns, exampleRows;
            try
            {
                sourceColumns = ParseCleanupColumns(QuickFillColumns);
                if (sourceColumns.IsEmpty) throw new ArgumentException("请输入至少一个源列，例如 A,B。");
                exampleRows = ParseQuickFillExampleRows();
            }
            catch (ArgumentException error) { Status = error.Message; return; }

            using var request = _fileRequests.Begin();
            if (request is null) return;
            bool overwrite = QuickFillOverwrite;
            SetFileBusy(true);
            Status = "正在根据样例分析填充规则…";
            try
            {
                var result = await Task.Run(() => WorksheetCleanup.PreviewQuickFill(snapshot, sheet.Id, target, sourceColumns,
                    exampleRows, overwrite, request.Token), request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    SetFileBusy(false);
                    if (!ReferenceEquals(_owner.Session, session) || !ReferenceEquals(session.Snapshot, snapshot) ||
                        _owner.ActiveSheet?.Id != sheet.Id)
                    {
                        Status = "工作表已更新，请重新预览。";
                        return;
                    }
                    ShowQuickFillPreview(result);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    SetFileBusy(false);
                    Status = error.Message;
                }).ConfigureAwait(false);
            }
        }

        private void ShowQuickFillPreview(WorksheetQuickFillPreview result)
        {
            _quickFill = result;
            CellAddress? witness = result.Status == WorksheetQuickFillStatus.Ambiguous
                ? result.Candidates.SelectMany(candidate => candidate.Rows).Where(row => !row.IsExample)
                    .GroupBy(row => row.Address).Where(group => group.Select(row => row.After).Distinct(StringComparer.Ordinal).Take(2).Count() == 2)
                    .Select(group => (CellAddress?)group.Key).FirstOrDefault()
                : null;
            _quickFillChoices = [.. result.Candidates.Select((candidate, index) =>
                new QuickFillChoice($"{index + 1}  {candidate.Description}", QuickFillChoiceDetails(candidate, witness)))];
            Notify(nameof(QuickFillChoices));
            Notify(nameof(QuickFillChoicesVisibility));
            Notify(nameof(QuickFillResultsVisibility));
            Notify(nameof(QuickFillExamplesUsed));
            Notify(nameof(QuickFillExamplesVisibility));
            if (result.Status == WorksheetQuickFillStatus.Ready && result.Candidates.Length == 1)
                QuickFillCandidateIndex = 0;
            else ReviewQuickFillCandidate();
        }

        private static string QuickFillChoiceDetails(WorksheetQuickFillCandidate candidate, CellAddress? witness)
        {
            var sample = witness.HasValue ? candidate.Rows.FirstOrDefault(row => row.Address == witness.Value) : null;
            string counts = $"填充 {candidate.FilledCount:N0}";
            if (candidate.UnresolvedCount > 0) counts += $" · 未解决 {candidate.UnresolvedCount:N0}";
            if (candidate.OverwriteCount > 0) counts += $" · 覆盖 {candidate.OverwriteCount:N0}";
            return sample is null ? counts : $"{sample.Address}  {sample.After ?? "未填充"} · {counts}";
        }

        private void ReviewQuickFillCandidate()
        {
            _plan = null;
            QuickFillConfirmed = false;
            if (_quickFill is not { } result) return;
            if (SelectedQuickFillCandidate is { } candidate && result.Status is WorksheetQuickFillStatus.Ready or WorksheetQuickFillStatus.Ambiguous)
            {
                string? errorMessage = null;
                try { _plan = result.CreatePlan(QuickFillCandidateIndex); }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
                {
                    errorMessage = error.Message;
                }
                _quickFillSamples = [.. candidate.Rows.OrderBy(row => row.IsExample ? 2 : row.Note is null ? 1 : 0).Select(Display)];
                Summary = QuickFillSummary(result, candidate.FilledCount);
                Status = errorMessage ?? (_plan is not { CanApply: true } ? "当前规则没有可应用的填充。"
                    : !_owner.CanEdit ? "只读会话。"
                    : _owner.HasSheetGroup ? "取消工作表组合后可应用填充。"
                    : candidate.OverwriteCount > 0 ? "检查原值和新值，然后确认覆盖。"
                    : result.Status == WorksheetQuickFillStatus.Ready ? result.Message : "已选择规则。请核对结果后应用。");
            }
            else
            {
                _quickFillSamples = [.. DistinguishingRows(result)];
                Summary = QuickFillSummary(result);
                Status = result.Message;
            }
            NotifyQuickFillReview();
        }

        private static string QuickFillSummary(WorksheetQuickFillPreview result, int? filled = null)
        {
            string summary = result.Target.ToString();
            if (filled is { } count) summary += $" · 填充 {count:N0} 格";
            if (result.SkippedHiddenRows != 0) summary += $" · 跳过 {result.SkippedHiddenRows:N0} 个隐藏行";
            if (result.SkippedExistingRows != 0) summary += $" · 保留 {result.SkippedExistingRows:N0} 个已有值";
            return summary;
        }

        private IEnumerable<QuickFillSample> DistinguishingRows(WorksheetQuickFillPreview preview)
        {
            const int maxRows = 8;
            return preview.Candidates.SelectMany((candidate, index) => candidate.Rows.Select(row => (Row: row, Rule: index + 1)))
                .Where(entry => !entry.Row.IsExample)
                .GroupBy(entry => entry.Row.Address)
                .Where(group => group.Select(entry => entry.Row.After).Distinct(StringComparer.Ordinal).Take(2).Count() > 1)
                .OrderBy(group => group.Key).Take(maxRows)
                .Select(group =>
                {
                    var first = group.First().Row;
                    var comparison = string.Join(" · ", group.Select(item => $"{item.Rule} {item.Row.After ?? "未填充"}"));
                    return MakeQuickFillSample(first.Address, first.Before, comparison, null);
                });
        }

        private QuickFillSample Display(WorksheetQuickFillRow row) =>
            MakeQuickFillSample(row.Address, row.Before, row.After ?? "未填充", row.IsExample ? "用于推断的样例" : row.Note);

        private QuickFillSample MakeQuickFillSample(CellAddress address, string? before, string? after, string? note) =>
            new(address.ToString(), before, after, note, new(() => LocateQuickFillCell(address)));

        private void LocateQuickFillCell(CellAddress address)
        {
            if (_quickFill is not { } result || _owner.ActiveSheet?.Id != result.SheetId ||
                _owner.Session?.Snapshot.Revision != result.Revision || _owner._grid is not { } grid) return;
            grid.Select(address, address, scroll: true);
        }

        private void ClearQuickFillPreview()
        {
            if (_quickFill is null) return;
            _quickFill = null;
            _quickFillChoices = [];
            _quickFillSamples = [];
            _quickFillCandidateIndex = -1;
            QuickFillConfirmed = false;
            Notify(nameof(QuickFillChoices));
            Notify(nameof(QuickFillChoicesVisibility));
            Notify(nameof(QuickFillCandidateIndex));
            Notify(nameof(QuickFillResultsVisibility));
            Notify(nameof(QuickFillExamplesUsed));
            Notify(nameof(QuickFillExamplesVisibility));
            NotifyQuickFillReview();
        }

        private void NotifyQuickFillReview()
        {
            Notify(nameof(QuickFillSamples));
            Notify(nameof(QuickFillSamplesVisibility));
            Notify(nameof(QuickFillSampleTitle));
            Notify(nameof(QuickFillConfirmVisibility));
            Apply.Requery();
        }

        private ImmutableArray<int> ParseQuickFillExampleRows()
        {
            if (string.IsNullOrWhiteSpace(QuickFillExampleRows)) return default;
            var rows = ImmutableArray.CreateBuilder<int>();
            foreach (string item in QuickFillExampleRows.Split([',', '，', '、'], StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out int row) ||
                    row is < 1 or > CellAddress.RowCount)
                    throw new ArgumentException("请输入样例行号，用逗号分隔，例如 2,4。");
                rows.Add(row - 1);
            }
            return rows.ToImmutable();
        }

        private static string FormatRows(ImmutableArray<int> rows) =>
            string.Join("、", rows.Take(12).Select(row => row + 1)) + (rows.Length > 12 ? $" 等 {rows.Length:N0} 行" : "");

        internal sealed record QuickFillChoice(string Caption, string Counts);

        internal sealed record QuickFillSample(string Address, string? Before, string? After, string? Note, WorksCommand Locate)
        {
            public Visibility NoteVisibility => UiState.Visible(!string.IsNullOrEmpty(Note));
        }
    }
}
