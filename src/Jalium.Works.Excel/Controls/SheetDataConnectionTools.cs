using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Xml;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class DataConnectionTools : Bindable, IDisposable
    {
        private readonly ExcelEditor _owner;
        private ImmutableArray<WorkbookDataConnection> _connections;
        private ImmutableArray<WorkbookDataStep> _steps = [];
        private ImmutableArray<string> _options = ["新建连接"];
        private WorkbookDataPreview? _preview;
        private CancellationTokenSource? _reading;
        private bool _open, _header = true, _accept, _updatingChoices;
        private int _selection, _encoding, _delimiter, _conversion;
        private Guid _destinationSheet;
        private string? _file;
        private string _name = "", _address = "A1", _projection = "", _convertColumn = "", _status = "";

        internal DataConnectionTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => owner.ActiveSheet is not null);
            ChooseFile = new(() => owner.Dispatcher.BeginInvoke(Pick), () => CanWrite && _reading is null);
            UseSelection = new(UseAnchor, () => CanWrite && Selected is null && owner._grid is not null);
            Preview = new(() => _ = PreviewAsync(), () => CanWrite && _reading is null && _file is not null && Name.Length != 0);
            Cancel = new(() => _reading?.Cancel(), () => _reading is not null);
            Apply = new(ApplyPreview, () => CanWrite && _preview is { CanApply: true } preview &&
                (preview.SchemaChanges.IsEmpty || AcceptDrift));
            Forget = new(Remove, () => CanWrite && Selected is not null && _reading is null);
            AddProjection = new(ProjectColumns, () => CanWrite && !string.IsNullOrWhiteSpace(Projection) && _steps.Length < 12);
            AddConversion = new(ConvertColumn, () => CanWrite && !string.IsNullOrWhiteSpace(ConvertField) && _steps.Length < 12);
            RemoveStep = new(() => SetSteps(_steps.RemoveAt(_steps.Length - 1)), () => CanWrite && !_steps.IsEmpty);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand ChooseFile { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Preview { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Forget { get; }
        public WorksCommand AddProjection { get; }
        public WorksCommand AddConversion { get; }
        public WorksCommand RemoveStep { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility PreviewVisibility => UiState.Visible(_preview is not null);
        public Visibility DriftVisibility => UiState.Visible(_preview is { SchemaChanges.IsEmpty: false });
        public Visibility IssuesVisibility => UiState.Visible(_preview is { } plan && (!plan.Issues.IsEmpty || plan.Steps.Any(step => !step.Issues.IsEmpty)));
        public Visibility ProgressVisibility => UiState.Visible(_reading is not null);
        public Visibility TextOptionsVisibility => UiState.Visible(SourceType is WorkbookDataConnector.Csv or WorkbookDataConnector.Tsv or WorkbookDataConnector.Text);
        public Visibility DelimiterVisibility => UiState.Visible(SourceType == WorkbookDataConnector.Text);
        public Visibility SavedVisibility => UiState.Visible(Selected is not null);
        public bool AnchorReadOnly => Selected is not null || !CanWrite;
        public ImmutableArray<string> Options => _options;
        public string DestinationSheet => _owner._workbook?.Sheets.FirstOrDefault(sheet => sheet.Id == _destinationSheet)?.Name ?? "未选择";
        public string SourceLabel => _file is not null ? Path.GetFileName(_file) : Selected?.Definition.Source.Label ?? "尚未选择本地文件";
        public string SavedSourceVersion => Selected is { } selected
            ? $"{selected.OutputRows - 1:N0} 条记录 · {selected.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm}\nSHA-256 {selected.SourceSha256}" : "";
        public string Name { get => _name; set { if (Set(ref _name, value ?? "")) Invalidate(); } }
        public string Address { get => _address; set { if (Set(ref _address, value ?? "")) Invalidate(); } }
        public string Projection { get => _projection; set { if (Set(ref _projection, value ?? "")) AddProjection.Requery(); } }
        public string ConvertField { get => _convertColumn; set { if (Set(ref _convertColumn, value ?? "")) AddConversion.Requery(); } }
        public int Conversion { get => _conversion; set { if (value is >= 0 and <= 2) Set(ref _conversion, value); } }
        public bool Header { get => _header; set { if (Set(ref _header, value)) Invalidate(); } }
        public bool AcceptDrift { get => _accept; set { if (Set(ref _accept, value)) Apply.Requery(); } }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public int Selection
        {
            get => _selection;
            set
            {
                if (_updatingChoices || value < 0 || value >= _options.Length || !Set(ref _selection, value)) return;
                LoadSelection();
            }
        }
        public int EncodingIndex
        {
            get => _encoding;
            set { if (value is >= 0 and <= 4 && Set(ref _encoding, value)) Invalidate(); }
        }
        public int DelimiterIndex
        {
            get => _delimiter;
            set { if (value is >= 0 and <= 3 && Set(ref _delimiter, value)) Invalidate(); }
        }
        public string StepSummary => _steps.IsEmpty ? "未添加变换步骤" : string.Join("\n", _steps.Select((step, index) =>
            step.Kind == WorkbookDataStepKind.SelectColumns
                ? $"{index + 1}. 保留列 · {string.Join("、", step.Columns)}"
                : $"{index + 1}. 转换 {step.Columns[0]} 为{TypeName(step.Type)}"));
        public string OutputSummary => _preview is { } plan
            ? $"{plan.RowCount:N0} 条记录 · {plan.OutputSchema.Length} 列\n{DescribeSchema(plan.OutputSchema)}" : "";
        public string DriftSummary => _preview is { } plan ? string.Join("\n", plan.SchemaChanges.Take(12).Select(item =>
            $"{item.Column} · {TypeName(item.Previous)} → {TypeName(item.Current)}")) : "";
        public string PreviewRows => _preview is { } plan ? string.Join("\n", plan.Sample.Take(6).Select((row, index) =>
            $"{index + 1}  " + string.Join("  |  ", row.Take(6).Select(value => Snippet(value.Display(culture: CultureInfo.InvariantCulture)))))) : "";
        public string PreviewSteps => _preview is { Steps.IsEmpty: false } plan ? string.Join("\n", plan.Steps.Select(step =>
            $"{step.Step}. {DescribeSchema(step.InputSchema, 4)} → {DescribeSchema(step.OutputSchema, 4)}")) : "";
        public string ErrorSummary => _preview is { } plan ? string.Join("\n", plan.Issues.Select(DescribeIssue)
            .Concat(plan.Steps.SelectMany(step => step.Issues.Select(issue => $"步骤 {step.Step} · {DescribeIssue(issue)}"))).Take(12)) : "";

        private WorkbookDataConnection? Selected => _selection > 0 && _selection <= _connections.Length ? _connections[_selection - 1] : null;
        private WorkbookDataConnector? SourceType => _file is { } file ? Connector(file) : Selected?.Definition.Source.Connector;
        private bool CanWrite => _open && _owner.CanEditStructure;

        internal void UpdateWorkbook(DocumentSnapshot snapshot)
        {
            Toggle.Requery();
            if (!_open || snapshot.Document is not WorkbookDocument book) return;
            if (_preview is { } plan && plan.Revision != snapshot.Revision)
            {
                Invalidate();
                Status = "工作簿已更新，请重新预览。";
            }
            if (_connections == book.DataConnections) { Requery(); return; }
            Guid? selected = Selected?.Definition.Id;
            _connections = book.DataConnections;
            _options = ["新建连接", .. _connections.Select(item => item.Definition.Name)];
            int index = _connections.IndexOf(_connections.FirstOrDefault(item => item.Definition.Id == selected)!);
            _updatingChoices = true;
            Notify(nameof(Options));
            _selection = index + 1;
            Notify(nameof(Selection));
            _updatingChoices = false;
            Notify(nameof(SavedVisibility)); Notify(nameof(SavedSourceVersion)); Notify(nameof(AnchorReadOnly));
            Requery();
        }

        private void TogglePane()
        {
            if (_open) { Close(); return; }
            if (_owner.Session is not { } session) return;
            _owner._tools.Cleanup.Close();
            _owner._tools.ExternalLinks.Close();
            _owner._tools.Audit.Close();
            _open = true;
            _connections = default;
            _selection = 0;
            Notify(nameof(IsOpen)); Notify(nameof(Visibility));
            UpdateWorkbook(session.Snapshot);
            LoadSelection();
        }

        private void LoadSelection()
        {
            _reading?.Cancel();
            _file = null;
            if (Selected is { Definition: var definition })
            {
                Name = definition.Name;
                _destinationSheet = definition.WorksheetId;
                Address = definition.Anchor.ToString();
                EncodingIndex = (int)definition.Source.Encoding;
                Header = definition.Source.FirstRowIsHeader;
                DelimiterIndex = definition.Source.TextDelimiter switch { ';' => 1, '\t' => 2, '|' => 3, _ => 0 };
                SetSteps(definition.Steps);
            }
            else
            {
                Name = "";
                EncodingIndex = 0; DelimiterIndex = 0; Header = true;
                UseAnchor();
                SetSteps([]);
            }
            Invalidate();
            Status = "选择本地文件，查看模式和样本后加载。";
            Notify(nameof(SourceLabel)); Notify(nameof(DestinationSheet)); Notify(nameof(AnchorReadOnly)); Notify(nameof(SavedVisibility));
            Notify(nameof(SavedSourceVersion)); NotifySourceOptions();
            Requery();
        }

        private void UseAnchor()
        {
            _destinationSheet = _owner._selectedSheet;
            Address = _owner._grid?.Anchor.ToString() ?? "A1";
            Notify(nameof(DestinationSheet));
            Invalidate();
        }

        private void Pick()
        {
            if (!CanWrite || Window.GetWindow(_owner) is not { } window) return;
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择本地数据文件",
                Filter = "数据文件 (*.csv;*.tsv;*.txt;*.json;*.xml)|*.csv;*.tsv;*.txt;*.json;*.xml",
                CheckFileExists = true
            };
            if (picker.ShowDialog(window) != true) return;
            if (Connector(picker.FileName) is null) { Status = "请选择已登记的数据文件格式。"; return; }
            _file = picker.FileName;
            if (Name.Length == 0) Name = Path.GetFileNameWithoutExtension(_file) ?? "";
            Notify(nameof(SourceLabel)); NotifySourceOptions();
            Invalidate();
            Status = "已选择文件。预览时读取并计算模式。";
        }

        private async Task PreviewAsync()
        {
            if (!CanWrite || _file is not { } file || Connector(file) is not { } connector || _owner.Session is not { } session) return;
            if (!CellAddress.TryParse(Address, out var address)) { Status = "请输入 A1 格式的加载位置。"; return; }
            _owner.CommitPendingInput();
            var snapshot = session.Snapshot;
            var request = new CancellationTokenSource();
            _reading = request;
            _preview = null;
            AcceptDrift = false;
            Status = "正在读取和预览…";
            NotifyPreview();
            Requery();
            var definition = new WorkbookDataConnectionDefinition(Selected?.Definition.Id ?? Guid.NewGuid(), Name.Trim(),
                new(connector, Path.GetFileName(file), (WorksheetTextEncoding)EncodingIndex, ",;\t|"[DelimiterIndex], Header),
                _destinationSheet, address, _steps);
            try
            {
                var plan = await Task.Run(async () =>
                {
                    await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    long length = input.Length;
                    if (length <= 0 || length > WorkbookDataConnections.MaximumBytes)
                        throw new InvalidDataException("来源文件为空或超出 4 MiB 预算。");
                    var bytes = new byte[(int)length];
                    await input.ReadExactlyAsync(bytes, request.Token).ConfigureAwait(false);
                    if (input.ReadByte() != -1) throw new InvalidDataException("预览过程中来源文件发生变化。");
                    return WorkbookDataConnections.Preview(snapshot, definition, bytes, DateTimeOffset.UtcNow, request.Token);
                }, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (_owner.Session != session || session.Snapshot.Revision != snapshot.Revision)
                {
                    Status = "工作簿已更新，请重新预览。";
                    return;
                }
                _preview = plan;
                Status = plan.CanApply ? "预览就绪。加载只使用本次预览的数据。" : "请检查以下问题后重新预览。";
            }
            catch (OperationCanceledException) { if (_open && _reading == request) Status = "已取消预览。"; }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or
                ArgumentException or System.Text.Json.JsonException or XmlException)
            { if (_open && _reading == request) Status = error.Message; }
            finally
            {
                if (_reading == request) { _reading = null; NotifyPreview(); Requery(); }
                request.Dispose();
            }
        }

        private void ApplyPreview()
        {
            if (!CanWrite || _preview is not { } plan || _owner.Session is not { } session) return;
            try
            {
                _owner.CommitPendingInput();
                session.Execute(WorkbookDataConnections.PrepareApply(plan, AcceptDrift, "Desktop"));
                int index = _connections.IndexOf(_connections.First(item => item.Definition.Id == plan.Definition.Id));
                _selection = index + 1;
                Notify(nameof(Selection)); Notify(nameof(SavedVisibility)); Notify(nameof(SavedSourceVersion)); Notify(nameof(AnchorReadOnly));
                Status = $"已加载 {plan.RowCount:N0} 条记录，可撤销。";
                Requery();
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { Status = error.Message; }
        }

        private void Remove()
        {
            if (!CanWrite || Selected is not { } item || _owner.Session is not { } session) return;
            try
            {
                session.Execute(new RemoveWorkbookDataConnection(item.Definition.Id), "Desktop");
                _selection = 0;
                Notify(nameof(Selection));
                LoadSelection();
                Status = "连接已移除，已有单元格值保留。";
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException) { Status = error.Message; }
        }

        private void ProjectColumns()
        {
            var fields = Projection.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length == 0 || fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length)
            { Status = "请用逗号分隔列名，并确保名称互不重复。"; return; }
            SetSteps(_steps.Add(new(WorkbookDataStepKind.SelectColumns, [.. fields])));
            Projection = "";
        }

        private void ConvertColumn()
        {
            var type = Conversion switch { 1 => WorkbookDataType.Boolean, 2 => WorkbookDataType.Text, _ => WorkbookDataType.Number };
            SetSteps(_steps.Add(new(WorkbookDataStepKind.ConvertColumn, [ConvertField.Trim()], type)));
            ConvertField = "";
        }

        private void SetSteps(ImmutableArray<WorkbookDataStep> steps)
        {
            _steps = steps;
            Notify(nameof(StepSummary));
            Invalidate();
        }

        private void Invalidate()
        {
            _reading?.Cancel();
            _preview = null;
            AcceptDrift = false;
            NotifyPreview();
            Requery();
        }

        private void NotifyPreview()
        {
            Notify(nameof(PreviewVisibility)); Notify(nameof(DriftVisibility)); Notify(nameof(IssuesVisibility)); Notify(nameof(ProgressVisibility));
            Notify(nameof(OutputSummary)); Notify(nameof(DriftSummary)); Notify(nameof(PreviewRows)); Notify(nameof(ErrorSummary)); Notify(nameof(PreviewSteps));
        }

        private void NotifySourceOptions()
        {
            Notify(nameof(TextOptionsVisibility)); Notify(nameof(DelimiterVisibility));
        }

        private void Requery()
        {
            Toggle.Requery(); ChooseFile.Requery(); UseSelection.Requery(); Preview.Requery(); Apply.Requery(); Cancel.Requery(); Forget.Requery();
            AddProjection.Requery(); AddConversion.Requery(); RemoveStep.Requery();
        }

        internal void Close()
        {
            _open = false;
            _file = null;
            Invalidate();
            Notify(nameof(IsOpen)); Notify(nameof(Visibility));
        }

        public void Dispose() => Close();

        private static WorkbookDataConnector? Connector(string path) => WorkbookDataConnections.Registered
            .FirstOrDefault(item => item.Extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase))?.Connector;
        private static string DescribeIssue(WorkbookDataDiagnostic issue) =>
            (issue.Row > 0 ? $"第 {issue.Row} 行 · " : "") + (issue.Column.Length > 0 ? issue.Column + " · " : "") + issue.Message;
        private static string DescribeSchema(ImmutableArray<WorkbookDataColumn> schema, int limit = 8) =>
            string.Join(" · ", schema.Take(limit).Select(column => $"{column.Name} [{TypeName(column.Type)}]")) + (schema.Length > limit ? " …" : "");
        private static string Snippet(string value)
        {
            string text = value.Replace('\r', ' ').Replace('\n', ' ');
            return text.Length > 24 ? text[..23] + "…" : text;
        }
        private static string TypeName(WorkbookDataType? kind) => kind switch
        {
            WorkbookDataType.Number => "数值", WorkbookDataType.Text => "文本", WorkbookDataType.Boolean => "布尔值",
            WorkbookDataType.Mixed => "混合", WorkbookDataType.Blank => "空值", _ => "无"
        };
    }
}
