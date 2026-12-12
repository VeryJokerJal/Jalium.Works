using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class GoalSeekTools : Bindable, IDisposable
    {
        private sealed record PreviewState(DocumentSnapshot Snapshot, WorkbookGoalSeekRequest Request,
            WorkbookGoalSeekResult Result, CellStyle? Style);

        private readonly ExcelEditor _owner;
        private readonly LatestUiRequest _requests = new();
        private PreviewState? _preview;
        private long? _runningRevision;
        private bool _open;
        private string _target = "", _input = "", _desired = "", _status = "";

        internal GoalSeekTools(ExcelEditor owner)
        {
            _owner = owner;
            Solver = new(owner, PreparePane);
            Analysis = new(owner, PreparePane);
            Toggle = new(TogglePane, () => owner.ActiveSheet is not null);
            UseTarget = new(() => { if (owner._grid is { } grid) Target = grid.Anchor.ToString(); }, () => owner._grid is not null);
            UseInput = new(() => { if (owner._grid is { } grid) Input = grid.Anchor.ToString(); }, () => owner._grid is not null);
            Run = new(() => _ = RunAsync(), () => owner.Session is not null && _runningRevision is null);
            Accept = new(Apply, () => owner.CanEdit && _preview is { Result.CanApply: true });
            Cancel = new(() => Reset("已取消试算。工作表没有更改。"), () => _preview is not null || _runningRevision is not null);
        }

        internal SolverTools Solver { get; }
        internal AnalysisTools Analysis { get; }
        public WorksCommand Toggle { get; }
        public WorksCommand UseTarget { get; }
        public WorksCommand UseInput { get; }
        public WorksCommand Run { get; }
        public WorksCommand Accept { get; }
        public WorksCommand Cancel { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility ResultVisibility => UiState.Visible(_preview?.Result.BestPoint is not null);
        public string Target { get => _target; set { if (Set(ref _target, value)) Reset(); } }
        public string Input { get => _input; set { if (Set(ref _input, value)) Reset(); } }
        public string Desired { get => _desired; set { if (Set(ref _desired, value)) Reset(); } }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string ResultTitle => _preview?.Result.Status is WorkbookGoalSeekStatus.Converged or WorkbookGoalSeekStatus.AlreadyAtTarget
            ? "目标结果" : "最佳试算";
        public string StartingInput => Value(_preview?.Result.OriginalInput ?? default);
        public string CandidateInput => Number(_preview?.Result.BestPoint?.Input);
        public string StartingResult => Value(_preview?.Result.InitialResult ?? default);
        public string CandidateResult => Number(_preview?.Result.BestPoint?.Result);
        public string Error => _preview is { Result.BestPoint: { } point } preview
            ? $"绝对误差 {point.AbsoluteError:G5}  ·  {preview.Result.Evaluations:N0} 次计算" : "";

        internal void Refresh(DocumentSnapshot snapshot)
        {
            Solver.Refresh(snapshot);
            Analysis.Refresh(snapshot);
            if (_preview is { } preview && (preview.Snapshot.Revision != snapshot.Revision || preview.Snapshot.Document.Id != snapshot.Document.Id) ||
                _runningRevision is { } running && running != snapshot.Revision)
                Reset("工作表已更新，请重新试算。");
            Requery();
        }

        internal void Requery()
        {
            Solver.Requery();
            Analysis.Requery();
            Toggle.Requery();
            UseTarget.Requery();
            UseInput.Requery();
            Run.Requery();
            Accept.Requery();
            Cancel.Requery();
        }

        internal void Close()
        {
            Solver.Close();
            Analysis.Close();
            IsOpen = false;
            Reset();
        }

        private void TogglePane()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner.ActiveSheet is null || _owner._grid is not { } grid) return;
            if (!_owner.TryCommitPendingInput()) return;
            PreparePane();
            Target = grid.Anchor.ToString();
            Input = Desired = "";
            IsOpen = true;
        }

        private void PreparePane()
        {
            Close();
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close(); tools.Validation.Close(); tools.Conditions.Close(); tools.Filters.Close();
            tools.Tables.Close(); tools.Pivots.Close(); tools.Print.Close(); tools.Cleanup.Close(); tools.Charts.Close();
            tools.CloseAnnotations(); tools.Audit.Close(); tools.Outline.Close(); tools.ArrayFormulas.Close();
            tools.Sparklines.Close(); tools.Scenarios.Close();
            tools.Calculation.Close(); tools.DataTables.Close(); tools.ExternalLinks.Close();
        }

        private async Task RunAsync()
        {
            Reset();
            _owner.CommitPendingInput();
            if (_owner.Session is not { } session || _owner.ActiveSheet is not { } sheet ||
                session.Snapshot is not { Document: WorkbookDocument workbook } snapshot) return;
            if (!CellAddress.TryParse(Target.AsSpan(), out var target) || !CellAddress.TryParse(Input.AsSpan(), out var changing))
            {
                Status = "请输入目标公式格和可变格地址，例如 B4 和 B3。";
                return;
            }
            if (!TryNumber(Desired, out double desired))
            {
                Status = "请输入数值目标。百分比可写为 5%。";
                return;
            }
            using var operation = _requests.Begin();
            if (operation is null) return;
            var request = new WorkbookGoalSeekRequest(new(sheet.Id, target), desired, new(sheet.Id, changing));
            var style = sheet.Cells.GetValueOrDefault(changing)?.Style;
            var token = operation.Token;
            _runningRevision = snapshot.Revision;
            Status = "正在试算…";
            Requery();
            try
            {
                var result = await Task.Run(() => WorkbookGoalSeek.Solve(workbook, request, token), token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, operation, () =>
                {
                    _runningRevision = null;
                    _preview = new(snapshot, request, result, style);
                    Status = result.CanApply && !_owner.CanEdit ? "当前工作表为只读，试算结果可供查看。" : result.Message;
                    NotifyResult();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, operation, () =>
                {
                    _runningRevision = null;
                    Status = error.Message;
                    NotifyResult();
                }).ConfigureAwait(false);
            }
        }

        private void Apply()
        {
            if (!_owner.RequireSingleWorksheet()) return;
            if (_preview is not { Result.CanApply: true, Result.BestPoint: { } point } preview || _owner.Session is not { IsReadOnly: false } session)
                return;
            _owner.CommitPendingInput();
            Reset();
            var input = preview.Request.Input;
            var cells = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(input.Address, WorkbookGoalSeek.CreateInput(point.Input, preview.Style));
            try
            {
                var command = new EditCommand(Guid.NewGuid(), preview.Snapshot.Document.Id, preview.Snapshot.Revision,
                    "local", new SetCells(input.SheetId, cells), "Desktop");
                session.Execute(command);
                Status = $"已写入 {input.Address}。可用撤销还原原值。";
            }
            catch (EditConflictException) { Status = "工作表已更新，请重新试算。"; }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { Status = error.Message; }
        }

        private void Reset(string message = "")
        {
            _requests.Cancel();
            _runningRevision = null;
            _preview = null;
            Status = message;
            NotifyResult();
        }

        private void NotifyResult()
        {
            Notify(nameof(ResultVisibility));
            Notify(nameof(ResultTitle));
            Notify(nameof(StartingInput));
            Notify(nameof(CandidateInput));
            Notify(nameof(StartingResult));
            Notify(nameof(CandidateResult));
            Notify(nameof(Error));
            Requery();
        }

        public void Dispose()
        {
            Solver.Dispose();
            Analysis.Dispose();
            _requests.Dispose();
        }

        private static string Value(FormulaValue value) => value.Kind == FormulaValueKind.Blank ? "空白" : value.Display();
        private static string Number(double? value) => value?.ToString("G15", CultureInfo.CurrentCulture) ?? "";

        internal static bool TryNumber(string text, out double number)
        {
            var span = text.AsSpan().Trim();
            bool percent = span.EndsWith("%", StringComparison.Ordinal);
            if (percent) span = span[..^1].TrimEnd();
            if (!double.TryParse(span, NumberStyles.Float, CultureInfo.CurrentCulture, out number) &&
                !double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return false;
            if (percent) number /= 100;
            return double.IsFinite(number);
        }
    }
}
