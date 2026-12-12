using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Params = Jalium.Works.Excel.ExcelAnalysisParameters;

namespace Jalium.Works.Excel;

/// <summary>Lookless host for the analysis editor, report preview and commit actions.</summary>
public sealed class WorkbookAnalysisPane : Control
{
    static WorkbookAnalysisPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkbookAnalysisPane),
        new FrameworkPropertyMetadata(typeof(WorkbookAnalysisPane)));
}

public partial class ExcelEditor
{
    /// <summary>Replace the trusted tool list for this editor. Pass an empty collection to disable analysis.</summary>
    public void SetAnalysisTools(IEnumerable<ExcelAnalysisTool> tools) => _tools.Analysis.Configure(tools);

    private sealed record AnalysisMetric(string Label, string Value);

    private sealed class AnalysisTools : Bindable, IDisposable
    {
        private readonly ExcelEditor _owner;
        private readonly Action _prepare;
        private readonly LatestUiRequest _requests = new();
        private ImmutableArray<ExcelAnalysisTool> _tools = ExcelAnalysisTools.Default;
        private ExcelAnalysisReport? _report;
        private Guid _sheet;
        private long? _revision;
        private bool _open, _rows, _labels, _visibleOnly, _residuals = true;
        private string _input = "", _alpha = "5%", _difference = "0", _window = "3", _smoothing = "0.2",
            _repeat = "1", _bins = "10", _status = "";
        private int _method, _section, _row;

        internal AnalysisTools(ExcelEditor owner, Action prepare)
        {
            _owner = owner;
            _prepare = prepare;
            Toggle = new(TogglePane, () => !_tools.IsEmpty && owner.ActiveSheet is { IsChartSheet: false });
            UseSelection = new(SelectRange);
            Group = new(value =>
            {
                if (!Set(ref _rows, value is "Rows", nameof(ByRows))) return;
                Notify(nameof(ByColumns));
                Reset();
            });
            Run = new(() => _ = RunAsync(), () => IsOpen && _revision is null && owner.Session is not null);
            Back = new(() => Reset("已保留分析设置。"));
            Insert = new(InsertReport, () => _report is not null && CanInsert);
            Previous = new(() => { _row--; UpdateRow(); }, () => Current is not null && _row > 0);
            Next = new(() => { _row++; UpdateRow(); }, () => Current is { } s && _row + 1 < s.Rows.Length);
        }

        internal void Configure(IEnumerable<ExcelAnalysisTool> tools)
        {
            ArgumentNullException.ThrowIfNull(tools);
            var source = tools.ToImmutableArray();
            if (source.Any(t => t is null) || source.Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != source.Length)
                throw new ArgumentException("分析工具不能为空或使用重复标识。", nameof(tools));
            Close();
            _tools = source;
            _method = 0;
            Notify(nameof(Methods));
            Notify(nameof(CommandVisibility));
            Notify(nameof(Method));
            UpdateParameters();
            Requery();
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Group { get; }
        public WorksCommand Run { get; }
        public WorksCommand Back { get; }
        public WorksCommand Insert { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility CommandVisibility => UiState.Visible(!_tools.IsEmpty);
        public Visibility FormVisibility => UiState.Visible(_revision is null);
        public Visibility BusyVisibility => UiState.Visible(_revision is not null && _report is null);
        public Visibility ReportVisibility => UiState.Visible(_report is not null);
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Input { get => _input; set { if (Set(ref _input, value)) Reset(); } }
        public bool ByRows => _rows;
        public bool ByColumns => !_rows;
        public bool Labels { get => _labels; set { if (Set(ref _labels, value)) Reset(); } }
        public bool VisibleOnly { get => _visibleOnly; set { if (Set(ref _visibleOnly, value)) Reset(); } }
        public bool Residuals { get => _residuals; set { if (Set(ref _residuals, value)) Reset(); } }
        public string Alpha { get => _alpha; set { if (Set(ref _alpha, value)) Reset(); } }
        public string Difference { get => _difference; set { if (Set(ref _difference, value)) Reset(); } }
        public string Window { get => _window; set { if (Set(ref _window, value)) Reset(); } }
        public string Smoothing { get => _smoothing; set { if (Set(ref _smoothing, value)) Reset(); } }
        public string Repeat { get => _repeat; set { if (Set(ref _repeat, value)) Reset(); } }
        public string Bins { get => _bins; set { if (Set(ref _bins, value)) Reset(); } }

        public ImmutableArray<string> Methods => [.. _tools.Select(t => t.Title)];
        public int Method
        {
            get => _method;
            set
            {
                if ((uint)value >= _tools.Length || !Set(ref _method, value)) return;
                UpdateParameters();
                Reset();
            }
        }

        private ExcelAnalysisTool? Tool => _tools.IsEmpty ? null : _tools[Method];
        public string Hint => Tool?.Hint ?? "";
        public string MethodTitle => Tool?.Title ?? "";
        private bool Has(Params parameter) => (Tool?.Parameters & parameter) == parameter;
        public Visibility AlphaVisibility => UiState.Visible(Has(Params.Alpha));
        public Visibility DifferenceVisibility => UiState.Visible(Has(Params.Difference));
        public Visibility WindowVisibility => UiState.Visible(Has(Params.Interval));
        public Visibility SmoothingVisibility => UiState.Visible(Has(Params.Smoothing));
        public Visibility RepeatVisibility => UiState.Visible(Has(Params.RowsPerSample));
        public Visibility BinsVisibility => UiState.Visible(Has(Params.Bins));
        public Visibility ResidualsVisibility => UiState.Visible(Has(Params.Residuals));

        private void UpdateParameters()
        {
            Notify(nameof(MethodTitle)); Notify(nameof(Hint)); Notify(nameof(AlphaVisibility)); Notify(nameof(DifferenceVisibility));
            Notify(nameof(WindowVisibility)); Notify(nameof(SmoothingVisibility)); Notify(nameof(RepeatVisibility));
            Notify(nameof(BinsVisibility)); Notify(nameof(ResidualsVisibility));
        }

        public string Source => _report?.Source ?? "";
        public string Summary => _report?.Output.Summary ?? "";
        public string Parameters => _report?.Output.Parameters ?? "";
        public ImmutableArray<string> Sections => _report is null ? [] : [.. _report.Output.Sections.Select(s => s.Title)];
        public int Section
        {
            get => _section;
            set
            {
                if (_report is null || (uint)value >= _report.Output.Sections.Length || !Set(ref _section, value)) return;
                _row = 0;
                UpdateRow();
            }
        }

        private ExcelAnalysisSection? Current => _report?.Output.Sections[Section];
        public string RowLabel => Current?.Rows[_row].Label ?? "";
        public string Position => Current is { } section ? $"{_row + 1} / {section.Rows.Length}" : "";
        public ImmutableArray<AnalysisMetric> Metrics => Current is not { } section ? [] :
            [.. section.Columns.Select((column, i) => new AnalysisMetric(column,
                section.Rows[_row].Values[i]?.ToString("G10", CultureInfo.CurrentCulture) ?? "—"))];

        private void UpdateRow()
        {
            Notify(nameof(RowLabel)); Notify(nameof(Position)); Notify(nameof(Metrics));
            Previous.Requery(); Next.Requery();
        }

        private void TogglePane()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is null || !_owner.TryCommitPendingInput() || Tool is null) return;
            _prepare();
            _sheet = sheet.Id;
            IsOpen = true;
            Reset();
            SelectRange();
            Requery();
        }

        private void SelectRange()
        {
            if (_owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet) return;
            if (grid.SelectionSet.Areas is not [var area])
            {
                Input = "";
                Status = "请选择一个连续区域。";
                return;
            }
            Input = area.ToString();
            Labels = (ByRows ? area.Right > area.Left : area.Bottom > area.Top) &&
                sheet.Cells.TryGetValue(new(area.Top, area.Left), out var first) &&
                !first.Input.StartsWith('=') && FormulaValue.FromCell(first).Kind == FormulaValueKind.Text;
        }

        private ExcelAnalysisRequest Request()
        {
            if (!WorksheetPrintSettings.TryParseArea(Input, out var range))
                throw new ArgumentException("请输入连续的数据范围，例如 A1:C20。");
            var options = new ExcelAnalysisOptions(Labels, ByRows, VisibleOnly, IncludeResiduals: Residuals);
            if (Has(Params.Alpha)) options = options with { Alpha = Number(Alpha, "显著性水平") };
            if (Has(Params.Difference)) options = options with { Difference = Number(Difference, "假设均值差") };
            if (Has(Params.Smoothing)) options = options with { SmoothingFactor = Number(Smoothing, "平滑系数") };
            if (Has(Params.RowsPerSample)) options = options with { RowsPerSample = Count(Repeat, "每块观测数") };
            if (Has(Params.Interval)) options = options with { Interval = Count(Window, "移动窗口") };
            if (Has(Params.Bins)) options = options with { Bins = Count(Bins, "分箱数") };
            return new(_sheet, range, Tool!, options);

            static double Number(string text, string label) => GoalSeekTools.TryNumber(text, out var value) ? value :
                throw new ArgumentException($"{label}需要有效数字。");
            static int Count(string text, string label) => int.TryParse(text, out int value) && value > 0 ? value :
                throw new ArgumentException($"{label}需要正整数。");
        }

        private async Task RunAsync()
        {
            if (!_owner.TryCommitPendingInput() || _owner.Session is not { } session || _owner.ActiveSheet?.Id != _sheet) return;
            var snapshot = session.Snapshot;
            ExcelAnalysisRequest request;
            try { request = Request(); }
            catch (ArgumentException ex) { Status = ex.Message; return; }
            using var operation = _requests.Begin();
            if (operation is null) return;
            var token = operation.Token;
            _revision = snapshot.Revision;
            Status = "正在计算并准备报告…";
            Update();
            try
            {
                var report = await Task.Run(() => ExcelSdk.CreateAnalysisReport(snapshot, request, token), token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, operation, () =>
                {
                    if (_owner.Session?.Snapshot.Revision != snapshot.Revision || _owner.ActiveSheet?.Id != _sheet)
                    { Reset("工作簿已更新，请重新分析。"); return; }
                    _report = report;
                    Status = CanInsert
                        ? $"将新建「{report.Worksheet.Name}」，结果不会随源数据更新。" : "当前仅可预览，不能插入工作表。";
                    Update();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, operation, () => Reset(error.Message)).ConfigureAwait(false);
            }
        }

        private bool CanInsert => _owner.CanEditStructure && _owner._workbook is { } book && ExcelAnalysisPreview.CanAddSheet(book);

        private void InsertReport()
        {
            if (!_owner.RequireSingleWorksheet() || !_owner.TryCommitPendingInput() || !CanInsert ||
                _owner.Session is not { } session || _report?.Worksheet is not { } sheet ||
                _revision is not { } revision || _owner.ActiveSheet?.Id != _sheet) return;
            try
            {
                session.Execute(new EditCommand(Guid.NewGuid(), session.Snapshot.Document.Id, revision, "local", new AddWorksheet(sheet), "Desktop"));
                Close();
                _owner.SelectSheet(sheet.Id);
                _owner.SetStatus($"已创建「{sheet.Name}」，可用一次撤销移除报告。");
                _owner.Activate();
            }
            catch (EditConflictException) { Reset("工作簿已更新，请重新分析。"); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { Reset(error.Message); }
        }

        private void Reset(string message = "")
        {
            Status = message;
            if (_revision is null) return;
            _requests.Cancel();
            _report = null;
            _revision = null;
            Update();
        }

        private void Update()
        {
            _section = _row = 0;
            Notify(nameof(FormVisibility)); Notify(nameof(BusyVisibility)); Notify(nameof(ReportVisibility));
            Notify(nameof(Source)); Notify(nameof(Summary)); Notify(nameof(Parameters)); Notify(nameof(Sections)); Notify(nameof(Section));
            UpdateRow();
            Requery();
        }

        internal void Refresh(DocumentSnapshot snapshot)
        {
            if (_revision is { } revision && revision != snapshot.Revision) Reset("工作簿已更新，请重新分析。");
        }

        internal void Requery() { Toggle.Requery(); Run.Requery(); Insert.Requery(); }
        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            Reset();
        }

        public void Dispose() => _requests.Dispose();
    }
}
