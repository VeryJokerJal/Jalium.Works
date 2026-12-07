using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ScenarioTools : Bindable, IDisposable
    {
        private readonly ExcelEditor _owner;
        private readonly LatestUiRequest _requests = new();
        private readonly WorksCommand[] _commands;
        private ImmutableArray<WorksheetScenario> _scenarios = [];
        private ImmutableArray<string> _names = [];
        private ImmutableArray<ScenarioChoice> _choices = [];
        private ImmutableArray<ScenarioInputRow> _inputs = [];
        private ImmutableArray<ScenarioSummaryRow> _rows = [];
        private WorksheetScenario? _saved;
        private WorksheetScenarioSet? _state;
        private Guid _sheetId;
        private bool _open, _summary, _loading, _dirty, _fieldsReadOnly;
        private int _selectedIndex = -1;
        private string _draftName = "", _comment = "", _resultCells = "", _status = "", _previewCaption = "";
        private long? _previewRevision;
        private WorkbookScenarioSummary? _preview;

        internal ScenarioTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => owner.ActiveSheet is { IsChartSheet: false });
            ManageTab = new(() => ShowSummary(false));
            SummaryTab = new(() => ShowSummary(true));
            New = new(NewDraft, CanManage);
            CaptureInputs = new(CaptureGridInputs, () => CanManage() && owner._grid is not null);
            Save = new(SaveDraft, () => CanManage() && _dirty && !Inputs.IsEmpty && !string.IsNullOrWhiteSpace(DraftName));
            Apply = new(ApplySaved, () => CanEditSheet() && _saved is not null && !_dirty && _saved.Inputs.Any(input => !input.Deleted));
            Delete = new(DeleteSaved, () => CanManage() && _saved is not null);
            CaptureResults = new(CaptureGridResults, () => owner._grid is not null);
            Compare = new(() => _ = CompareAsync(), () => owner.Session is not null && _choices.Any(choice => choice.Included) && !IsComparing);
            Cancel = new(() => ResetPreview("已取消试算。"), () => _previewRevision is not null);
            InsertSummary = new(InsertReport, () => owner.CanEditStructure && _preview is not null);
            _commands = [Toggle, New, CaptureInputs, Save, Apply, Delete, CaptureResults, Compare, Cancel, InsertSummary];
        }

        public WorksCommand Toggle { get; }
        public WorksCommand ManageTab { get; }
        public WorksCommand SummaryTab { get; }
        public WorksCommand New { get; }
        public WorksCommand CaptureInputs { get; }
        public WorksCommand Save { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Delete { get; }
        public WorksCommand CaptureResults { get; }
        public WorksCommand Compare { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand InsertSummary { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public bool IsSummary => _summary;
        public bool IsManaging => !_summary;
        public bool FieldsReadOnly { get => _fieldsReadOnly; private set => Set(ref _fieldsReadOnly, value); }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility ManageVisibility => UiState.Visible(IsManaging);
        public Visibility SummaryVisibility => UiState.Visible(IsSummary);
        public Visibility PreviewVisibility => UiState.Visible(_preview is not null);
        public Visibility ComparingVisibility => UiState.Visible(IsComparing);
        public Visibility SavedVisibility => UiState.Visible(_saved is not null);
        public ImmutableArray<string> Names { get => _names; private set => Set(ref _names, value); }
        public ImmutableArray<ScenarioChoice> Choices { get => _choices; private set => Set(ref _choices, value); }
        public ImmutableArray<ScenarioInputRow> Inputs { get => _inputs; private set => Set(ref _inputs, value); }
        public ImmutableArray<ScenarioSummaryRow> Rows { get => _rows; private set => Set(ref _rows, value); }
        public string DraftName { get => _draftName; set { if (Set(ref _draftName, value)) MarkDirty(); } }
        public string Comment { get => _comment; set { if (Set(ref _comment, value)) MarkDirty(); } }
        public string ResultCells { get => _resultCells; set { if (Set(ref _resultCells, value) && !_loading) ResetPreview(); } }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string PreviewCaption { get => _previewCaption; private set => Set(ref _previewCaption, value); }
        public string InputCount => $"{Inputs.Length} / {WorkbookScenarios.MaximumInputs}";
        public string LastShown => _scenarios.FirstOrDefault(item => item.Id == _state?.ShownId) is { } item
            ? $"上次应用 · {item.Name}" : "";

        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                if (_loading || value < -1 || value >= _scenarios.Length || !Set(ref _selectedIndex, value)) return;
                LoadDraft(value >= 0 ? _scenarios[value] : null);
            }
        }

        private bool IsComparing => _previewRevision is not null && _preview is null;
        private bool CanEditSheet() => _owner.CanEdit && !_owner.HasSheetGroup && _owner.ActiveSheet is { IsChartSheet: false };
        private bool CanManage() => CanEditSheet() && _owner.ActiveSheet?.Protection is null;

        internal void Refresh(DocumentSnapshot? snapshot = null)
        {
            FieldsReadOnly = !CanManage();
            if (snapshot is not null && _previewRevision is { } revision && snapshot.Revision != revision)
                ResetPreview("工作簿已更新，请重新试算。");
            if (IsOpen && _owner.ActiveSheet is { } sheet) Sync(sheet);
            Requery();
        }

        internal void Sync(Worksheet sheet)
        {
            if (!IsOpen) return;
            if (sheet.IsChartSheet) { Close(); return; }
            bool changedSheet = _sheetId != sheet.Id;
            if (!changedSheet && ReferenceEquals(_state, sheet.ScenarioSet) &&
                _scenarios.SequenceEqual((sheet.ScenarioSet?.Items ?? []).Where(item => WorkbookScenarios.CanSee(sheet, item))))
                return;
            var previous = changedSheet ? null : _saved?.Id;
            _sheetId = sheet.Id;
            _state = sheet.ScenarioSet;
            _scenarios = [.. (sheet.ScenarioSet?.Items ?? []).Where(item => WorkbookScenarios.CanSee(sheet, item))];
            var inclusions = changedSheet ? new Dictionary<Guid, bool>() : Choices.ToDictionary(choice => choice.Id, choice => choice.Included);
            _loading = true;
            Names = [.. _scenarios.Select(item => item.Name)];
            Choices = [.. _scenarios.Select(item => new ScenarioChoice(item.Id, item.Name,
                inclusions.GetValueOrDefault(item.Id, true), () => ResetPreview()))];
            if (changedSheet) ResultCells = string.Join(", ", _state?.SummaryRanges ?? []);
            _loading = false;
            var selected = IndexOf(previous ?? _state?.CurrentId);
            if (changedSheet && selected < 0 && !_scenarios.IsEmpty) selected = 0;
            Set(ref _selectedIndex, selected, nameof(SelectedIndex));
            if (changedSheet || previous is not null) LoadDraft(selected < 0 ? null : _scenarios[selected]);
            ResetPreview();
            Notify(nameof(LastShown));
        }

        private int IndexOf(Guid? id)
        {
            for (int index = 0; index < _scenarios.Length; index++)
                if (_scenarios[index].Id == id) return index;
            return -1;
        }

        private void TogglePane()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner.ActiveSheet is not { IsChartSheet: false } sheet || !_owner.TryCommitPendingInput()) return;
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close(); tools.Validation.Close(); tools.Conditions.Close(); tools.Filters.Close();
            tools.Tables.Close(); tools.Pivots.Close(); tools.Print.Close(); tools.Cleanup.Close(); tools.Charts.Close();
            tools.CloseAnnotations(); tools.Audit.Close(); tools.Outline.Close(); tools.GoalSeek.Close();
            tools.ArrayFormulas.Close(); tools.Sparklines.Close(); tools.ExternalLinks.Close(); tools.Calculation.Close(); tools.DataTables.Close();
            IsOpen = true;
            Sync(sheet);
            Refresh();
        }

        internal void Close()
        {
            IsOpen = false;
            _sheetId = Guid.Empty;
            _state = null;
            ShowSummary(false);
            ResetPreview();
        }

        private void ShowSummary(bool show)
        {
            if (!Set(ref _summary, show, nameof(IsSummary))) return;
            if (!show) ResetPreview();
            Status = "";
            Notify(nameof(IsManaging));
            Notify(nameof(ManageVisibility));
            Notify(nameof(SummaryVisibility));
        }

        private void NewDraft()
        {
            Set(ref _selectedIndex, -1, nameof(SelectedIndex));
            LoadDraft(null);
        }

        private void LoadDraft(WorksheetScenario? scenario)
        {
            _saved = scenario;
            _loading = true;
            DraftName = scenario?.Name ?? "";
            Comment = scenario?.Comment ?? "";
            ReplaceInputs((scenario?.Inputs ?? []).Select(input => new ScenarioInputRow(input, MarkDirty)));
            _loading = false;
            _dirty = false;
            Status = "";
            Notify(nameof(SavedVisibility));
            Requery();
        }

        private void ReplaceInputs(IEnumerable<ScenarioInputRow> inputs)
        {
            Inputs = [.. inputs];
            Notify(nameof(InputCount));
        }

        private void CaptureGridInputs()
        {
            if (!_owner.TryCommitPendingInput() || _owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet ||
                _owner._calculation is not { } calculation) return;
            var selection = grid.SelectionSet;
            if (selection.CellCount > WorkbookScenarios.MaximumInputs)
            {
                Status = "请在表格中选择至多 32 个输入格。";
                return;
            }
            var prior = Inputs.Where(row => !row.Input.Deleted).ToDictionary(row => row.Input.Address);
            ReplaceInputs(Addresses(selection.Areas).Order().Select(address =>
                prior.GetValueOrDefault(address) ?? new(new(address, calculation.Inspect(sheet.Id, address).DisplayValue), MarkDirty)));
            MarkDirty();
        }

        private void SaveDraft()
        {
            if (!_owner.TryCommitPendingInput() || _owner.ActiveSheet is not { } sheet) return;
            var scenario = (_saved ?? new(Guid.NewGuid(), DraftName.Trim(), [])) with
            {
                Name = DraftName.Trim(), Comment = string.IsNullOrEmpty(Comment) ? null : Comment,
                Inputs = [.. Inputs.Select(row => row.WithValue())]
            };
            if (!WorkbookScenarios.ValidDefinition(scenario))
            {
                Status = "请输入方案名称，并为每个输入格提供至多 255 个字符的值。";
                return;
            }
            if (_scenarios.Any(item => item.Id != scenario.Id && item.Name.Equals(scenario.Name, StringComparison.OrdinalIgnoreCase)))
            {
                Status = "此工作表已有同名方案。";
                return;
            }
            if (!_owner.Execute(new SetWorksheetScenario(sheet.Id, scenario))) return;
            if (_owner.ActiveSheet is { } updated) Sync(updated);
            int index = IndexOf(scenario.Id);
            Set(ref _selectedIndex, index, nameof(SelectedIndex));
            LoadDraft(index >= 0 ? _scenarios[index] : scenario);
            Status = $"已保存「{scenario.Name}」。";
        }

        private void ApplySaved()
        {
            if (_saved is not { } scenario || !_owner.TryCommitPendingInput()) return;
            if (_owner.Execute(new ApplyWorksheetScenario(_sheetId, scenario.Id)))
                Status = $"已应用「{scenario.Name}」。撤销可还原输入。";
        }

        private void DeleteSaved()
        {
            if (_saved is not { } scenario || !_owner.TryCommitPendingInput()) return;
            if (!_owner.Execute(new DeleteWorksheetScenario(_sheetId, scenario.Id))) return;
            NewDraft();
            Status = $"已删除「{scenario.Name}」。";
        }

        private void MarkDirty()
        {
            if (_loading) return;
            _dirty = true;
            Status = "";
            Requery();
        }

        private void CaptureGridResults()
        {
            if (_owner._grid is not { } grid) return;
            var selection = grid.SelectionSet;
            if (selection.CellCount > WorkbookScenarioAnalysis.MaximumResultCells)
            {
                Status = $"请选择至多 {WorkbookScenarioAnalysis.MaximumResultCells} 个结果格。";
                return;
            }
            ResultCells = string.Join(", ", selection.Areas);
        }

        private async Task CompareAsync()
        {
            if (!_owner.TryCommitPendingInput() || _owner.Session?.Snapshot is not { Document: WorkbookDocument book } snapshot) return;
            var selected = Choices.Where(choice => choice.Included).Select(choice => choice.Id).ToImmutableArray();
            Guid sheetId = _sheetId;
            var ranges = new List<CellRange>();
            long count = 0;
            foreach (string reference in ResultCells.Split([',', '，', ';', '；', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!WorksheetPrintSettings.TryParseArea(reference, out var range) ||
                    (count += range.Count) > WorkbookScenarioAnalysis.MaximumResultCells)
                {
                    Status = "请输入至多 256 个结果格，例如 D4, F7:F9。";
                    return;
                }
                ranges.Add(range);
            }
            var results = Addresses(ranges).Select(address => new WorksheetFormulaCell(sheetId, address)).ToImmutableArray();
            using var request = _requests.Begin();
            if (request is null) return;
            _previewRevision = snapshot.Revision;
            _preview = null;
            Rows = [];
            Status = "正在比较方案…";
            NotifyPreview();
            var token = request.Token;
            try
            {
                var summary = await Task.Run(() => WorkbookScenarioAnalysis.Compare(book, sheetId, selected, results, token), token)
                    .ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () => Present(summary)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => ResetPreview(error.Message)).ConfigureAwait(false);
            }
        }

        private void Present(WorkbookScenarioSummary summary)
        {
            _preview = summary;
            int count = Math.Min(8, summary.Scenarios.Length);
            var results = summary.Rows.Where(row => row.IsResult);
            var rows = results.Any() ? results : summary.Rows;
            Rows = [.. rows.Take(16).Select(row => new ScenarioSummaryRow(row.Label,
                [new("当前值", Display(row, row.Current)), .. row.Values.Take(count).Select((value, index) =>
                    new ScenarioSummaryValue(summary.Scenarios[index].Name, Display(row, value)))]))];
            PreviewCaption = $"{summary.Scenarios.Length} 个方案 · {summary.Rows.Count(row => row.IsResult)} 个结果格";
            if (rows.Skip(Rows.Length).Any() || count < summary.Scenarios.Length) PreviewCaption += " · 节选";
            Status = summary.HasUnverifiedValues ? "标记为 † 的结果需要复算或源公式无法计算。" : "";
            NotifyPreview();

            string Display(WorkbookScenarioSummaryRow row, FormulaInspection result)
            {
                var text = result.Value.Display(row.Format, CultureInfo.CurrentCulture, summary.DateSystem);
                return (text.Length == 0 ? "空白" : text) + (WorkbookScenarioSummary.Unverified(result) ? " †" : "");
            }
        }

        private void InsertReport()
        {
            if (_preview is not { } result || _previewRevision is not { } revision || !_owner.RequireSingleWorksheet() ||
                !_owner.TryCommitPendingInput() || _owner.Session is not { } session ||
                session.Snapshot is not { Document: WorkbookDocument book } snapshot) return;
            if (snapshot.Revision != revision)
            {
                ResetPreview("工作簿已更新，请重新试算。");
                return;
            }
            var report = result.ToWorksheet(book);
            try
            {
                session.Execute(new EditCommand(Guid.NewGuid(), book.Id, revision, "local", new AddWorksheet(report), "Desktop"));
                Close();
                _owner.SelectSheet(report.Id);
                _owner.SetStatus($"已创建「{report.Name}」。");
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            {
                Status = error.Message;
            }
        }

        private static IEnumerable<CellAddress> Addresses(IEnumerable<CellRange> ranges) =>
            ranges.SelectMany(range => Enumerable.Range(range.Top, range.Bottom - range.Top + 1)
                .SelectMany(row => Enumerable.Range(range.Left, range.Right - range.Left + 1).Select(column => new CellAddress(row, column))))
                .Distinct();

        private void ResetPreview(string message = "")
        {
            _requests.Cancel();
            _previewRevision = null;
            _preview = null;
            Rows = [];
            Status = message;
            NotifyPreview();
        }

        private void Requery()
        {
            foreach (var command in _commands) command.Requery();
        }

        private void NotifyPreview()
        {
            Notify(nameof(PreviewVisibility));
            Notify(nameof(ComparingVisibility));
            Requery();
        }

        public void Dispose() => _requests.Dispose();
    }

    private sealed class ScenarioInputRow : Bindable
    {
        private readonly string _original;
        private readonly Action _modified;
        private string _value;

        internal ScenarioInputRow(WorksheetScenarioInput input, Action modified)
        {
            Input = input;
            _original = input.GetInputText(CultureInfo.CurrentCulture);
            _value = _original;
            _modified = modified;
        }

        internal WorksheetScenarioInput Input { get; }
        public string Address => Input.Deleted ? $"{Input.Address} · 已删除" : Input.Address.ToString();
        public bool IsReadOnly => Input.Deleted;
        public string Value { get => _value; set { if (Set(ref _value, value)) _modified(); } }

        internal WorksheetScenarioInput WithValue() => Value == _original ? Input :
            Input with { Value = WorksheetScenarioInput.Parse(Value, CultureInfo.CurrentCulture) };
    }

    private sealed class ScenarioChoice(Guid id, string name, bool included, Action modified) : Bindable
    {
        private bool _included = included;
        internal Guid Id { get; } = id;
        public string Name { get; } = name;
        public bool Included { get => _included; set { if (Set(ref _included, value)) modified(); } }
    }

    private sealed record ScenarioSummaryRow(string Label, ImmutableArray<ScenarioSummaryValue> Values);
    private sealed record ScenarioSummaryValue(string Name, string Value);
}
