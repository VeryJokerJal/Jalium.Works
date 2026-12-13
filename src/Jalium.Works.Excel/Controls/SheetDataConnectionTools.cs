using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class DataConnectionTools : Bindable, IDisposable
    {
        private static readonly ImmutableArray<(WorkbookDataConnector Kind, string Label)> SourceKinds =
        [
            (WorkbookDataConnector.Csv, "CSV 文件"),
            (WorkbookDataConnector.Tsv, "TSV 文件"),
            (WorkbookDataConnector.Text, "文本文件"),
            (WorkbookDataConnector.Json, "JSON 文件"),
            (WorkbookDataConnector.Xml, "XML 文件"),
            (WorkbookDataConnector.Workbook, "工作簿"),
            (WorkbookDataConnector.Folder, "文件夹"),
            (WorkbookDataConnector.Http, "HTTP / HTTPS"),
            (WorkbookDataConnector.OData, "OData"),
            (WorkbookDataConnector.Sqlite, "SQLite"),
            (WorkbookDataConnector.Odbc, "ODBC"),
            (WorkbookDataConnector.OleDb, "OLE DB"),
            (WorkbookDataConnector.Database, "数据库（SDK 宿主）")
        ];
        private static readonly ImmutableArray<string> SourceNames = [.. SourceKinds.Select(item => item.Label)];
        private static readonly ImmutableArray<string> Formats = ["CSV", "TSV", "文本", "JSON", "XML"];

        private readonly ExcelEditor _owner;
        private readonly Dictionary<Guid, SourceBinding> _boundSources = [];
        private ImmutableArray<WorkbookDataConnection> _connections = [];
        private ImmutableArray<WorkbookDataStep> _steps = [];
        private ImmutableArray<string> _options = ["新建连接"];
        private WorkbookDataPreview? _preview;
        private SourceBinding? _previewBinding;
        private DocumentSession? _bindingSession;
        private CancellationTokenSource? _reading;
        private PasswordBox? _credentialBox;
        private bool _open, _header = true, _accept, _updatingChoices;
        private int _selection, _connector, _format, _auth, _encoding, _delimiter, _previewView;
        private Guid _destinationSheet;
        private string _location = "", _sheet = "", _range = "", _query = "", _account = "";
        private string _name = "", _address = "A1", _status = "";

        internal DataConnectionTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => owner.ActiveSheet is not null);
            ChooseFile = new(() => owner.Dispatcher.BeginInvoke(Pick), () => CanWrite && !IsReading && TakesPath);
            UseSelection = new(UseAnchor, () => CanWrite && Selected is null && owner._grid is not null);
            Preview = new(() => _ = PreviewAsync(), () => CanWrite && !IsReading && Name.Trim().Length != 0 && SourceReady);
            Cancel = new(() =>
            {
                _reading?.Cancel();
                _refreshReading?.Cancel();
            }, () => IsReading);
            Apply = new(ApplyPreview, () => CanWrite && !IsReading && _preview is { CanApply: true } preview &&
                (!preview.RequiresSchemaConsent || AcceptDrift));
            Forget = new(Remove, () => CanWrite && Selected is not null && !IsReading);
            Steps = new(this);
            InitializeRefreshCommands();
        }

        public WorksCommand Toggle { get; }
        public WorksCommand ChooseFile { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Preview { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Forget { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility PreviewVisibility => UiState.Visible(_preview is not null);
        public Visibility DriftVisibility => UiState.Visible(_preview is { RequiresSchemaConsent: true });
        public Visibility IssuesVisibility => UiState.Visible(ErrorSummary.Length != 0);
        public Visibility StepDetailVisibility => UiState.Visible(CurrentPreviewStep is not null);
        public Visibility ReferencePreviewVisibility => UiState.Visible(_preview is { References.IsEmpty: false });
        public Visibility ProgressVisibility => UiState.Visible(IsReading);
        public Visibility EncodingVisibility => UiState.Visible(WorkbookDataConnections.IsTextualConnector(Representation) || Connector == WorkbookDataConnector.OData);
        public Visibility HeaderVisibility => UiState.Visible(Representation is WorkbookDataConnector.Csv or WorkbookDataConnector.Tsv or WorkbookDataConnector.Text or WorkbookDataConnector.Workbook);
        public Visibility DelimiterVisibility => UiState.Visible(Representation == WorkbookDataConnector.Text);
        public Visibility FileVisibility => UiState.Visible(TakesPath);
        public Visibility WorkbookVisibility => UiState.Visible(Connector == WorkbookDataConnector.Workbook);
        public Visibility FormatVisibility => UiState.Visible(HasFormat);
        public Visibility WebVisibility => UiState.Visible(TakesUrl);
        public Visibility AccountVisibility => UiState.Visible(TakesUrl && _auth == 2);
        public Visibility CredentialVisibility => UiState.Visible(TakesDriver || TakesUrl && _auth != 0);
        public Visibility QueryVisibility => UiState.Visible(TakesDriver || Connector == WorkbookDataConnector.Sqlite);
        public Visibility HostVisibility => UiState.Visible(Connector == WorkbookDataConnector.Database);
        public Visibility SavedVisibility => UiState.Visible(Selected is not null);
        public bool AnchorReadOnly => Selected is not null || !CanWrite;
        public ImmutableArray<string> Options => _options;
        public ImmutableArray<string> ConnectorChoices => SourceNames;
        public ImmutableArray<string> FormatChoices => Formats;
        public string PickText => Connector == WorkbookDataConnector.Folder ? "选择文件夹" : "选择文件";
        public string PreviewText => Selected is null ? "预览数据" : "预览刷新";
        public string CredentialLabel => TakesDriver ? "连接字符串" : _auth == 2 ? "密码" : "访问令牌";
        public string DestinationSheet => _owner._workbook?.Sheets.FirstOrDefault(sheet => sheet.Id == _destinationSheet)?.Name ?? "未选择";
        private string SourceLabel
        {
            get
            {
                if (_location.Length == 0) return Selected?.Definition.Source.Label ?? "尚未选择来源";
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(_location));
                return name.Length != 0 ? name : SourceNames[_connector];
            }
        }
        public string SavedSourceVersion => Selected is { } selected
            ? $"{selected.Definition.Source.Label} · {selected.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {selected.OutputRows - 1:N0} 条记录" : "";
        public string Name { get => _name; set { if (Set(ref _name, value ?? "")) Invalidate(); } }
        public string Address { get => _address; set { if (Set(ref _address, value ?? "")) Invalidate(); } }
        public string Location { get => _location; set { if (Set(ref _location, value ?? "")) Invalidate(); } }
        public string SourceSheet { get => _sheet; set { if (Set(ref _sheet, value ?? "")) Invalidate(); } }
        public string SourceRange { get => _range; set { if (Set(ref _range, value ?? "")) Invalidate(); } }
        public string Query { get => _query; set { if (Set(ref _query, value ?? "")) Invalidate(); } }
        public string Account { get => _account; set { if (Set(ref _account, value ?? "")) Invalidate(); } }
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

        public int ConnectorIndex
        {
            get => _connector;
            set
            {
                if (_updatingChoices || value < 0 || value >= SourceKinds.Length || !Set(ref _connector, value)) return;
                LoadSource(null);
                FormatIndex = DefaultFormat(Connector);
                Invalidate();
                NotifySourceOptions();
                Status = SourcePrompt();
            }
        }

        public int FormatIndex
        {
            get => _format;
            set
            {
                if (value < 0 || value >= Formats.Length || !Set(ref _format, value)) return;
                Invalidate();
                NotifyFormatOptions();
            }
        }

        public int Authentication
        {
            get => _auth;
            set
            {
                if (value is < 0 or > 2 || !Set(ref _auth, value)) return;
                SetSecret("");
                Invalidate();
                NotifyCredentialOptions();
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

        public ImmutableArray<string> PreviewChoices => _preview is { } plan
            ? ["加载结果", .. plan.Definition.Steps.Select((step, index) => $"{index + 1}. {QueryStepEditor.StepName(step)}")]
            : ["加载结果"];
        public int PreviewView
        {
            get => _previewView;
            set { if (value >= 0 && value <= (_preview?.Steps.Length ?? 0) && Set(ref _previewView, value)) NotifyPreviewView(); }
        }
        public string OutputSummary => _preview is { } plan
            ? $"{(CurrentPreviewStep?.RowCount ?? plan.RowCount):N0} 条记录 · {DisplayedSchema.Length} 列" : "";
        public string DriftSummary => _preview is { } plan ? string.Join("\n",
            plan.SchemaChanges.Select(item => DescribeChange("来源", item))
                .Concat(plan.OutputSchemaChanges.Select(item => DescribeChange("结果", item)))) : "";
        public ImmutableArray<string> PreviewColumns => [.. DisplayedSchema.Select(column => $"{column.Name} · {TypeName(column.Type)}")];
        public ImmutableArray<ImmutableArray<string>> PreviewRows => _preview is { } plan
            ? [.. (CurrentPreviewStep?.Sample ?? plan.Sample)
                .Select(row => row.Select(value => value.Display(culture: CultureInfo.InvariantCulture)).ToImmutableArray())] : [];
        public string PreviewSteps => CurrentPreviewStep is { } step
            ? $"输入 · {DescribeSchema(step.InputSchema)}\n输出 · {DescribeSchema(step.OutputSchema)}" : "";
        public string ReferenceSummary => _preview is { } plan ? string.Join("\n", plan.References.Select(reference =>
            $"{_connections.FirstOrDefault(item => item.Definition.Id == reference.ConnectionId)?.Definition.Name} · {reference.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm}")) : "";
        public string ErrorSummary => _preview is { } plan ? string.Join("\n", CurrentPreviewStep is { } active
            ? active.Issues.Select(DescribeIssue).Take(12)
            : plan.Issues.Select(DescribeIssue)
                .Concat(plan.Steps.SelectMany(step => step.Issues.Select(issue => $"步骤 {step.Step} · {DescribeIssue(issue)}"))).Take(12)) : "";

        private WorkbookDataStepPreview? CurrentPreviewStep => _preview is { } plan && _previewView > 0 &&
            _previewView <= plan.Steps.Length ? plan.Steps[_previewView - 1] : null;
        private ImmutableArray<WorkbookDataColumn> DisplayedSchema => CurrentPreviewStep?.OutputSchema ?? _preview?.OutputSchema ?? [];
        private static string DescribeChange(string scope, WorkbookDataSchemaChange change) =>
            $"{scope} · {change.Column} · {TypeName(change.Previous)} → {TypeName(change.Current)}";

        private WorkbookDataConnection? Selected => _selection > 0 && _selection <= _connections.Length ? _connections[_selection - 1] : null;
        private WorkbookDataConnector Connector => SourceKinds[_connector].Kind;
        private WorkbookDataConnector Representation => HasFormat ? SourceKinds[_format].Kind : Connector;
        private bool HasFormat => Connector is WorkbookDataConnector.Folder or WorkbookDataConnector.Http;
        private bool TakesUrl => Connector is WorkbookDataConnector.Http or WorkbookDataConnector.OData;
        private bool TakesDriver => Connector is WorkbookDataConnector.Odbc or WorkbookDataConnector.OleDb;
        private bool TakesPath => WorkbookDataConnections.IsTextualConnector(Connector) ||
            Connector is WorkbookDataConnector.Folder or WorkbookDataConnector.Workbook or WorkbookDataConnector.Sqlite;
        private bool CanWrite => _open && _owner.CanEditStructure;
        private string Secret => _credentialBox?.Password ?? "";
        private bool SourceReady => TakesPath ? _location.Length != 0 && (Connector != WorkbookDataConnector.Sqlite || !string.IsNullOrWhiteSpace(Query)) :
            TakesUrl ? !string.IsNullOrWhiteSpace(Location) && (_auth == 0 || Secret.Length != 0 && (_auth != 2 || Account.Length != 0)) :
            TakesDriver && !string.IsNullOrWhiteSpace(Query) && Secret.Length != 0 && (Connector != WorkbookDataConnector.OleDb || OperatingSystem.IsWindows());

        internal void BindCredential(PasswordBox? part)
        {
            string password = Secret;
            if (_credentialBox is { } previous)
            {
                previous.PasswordChanged -= CredentialChanged;
                previous.Password = "";
            }
            _credentialBox = part;
            if (part is null) return;
            part.Password = password;
            part.PasswordChanged += CredentialChanged;
        }

        private void CredentialChanged(object sender, RoutedEventArgs e) => Invalidate();
        private void SetSecret(string value)
        {
            if (_credentialBox is { } box && box.Password != value) box.Password = value;
        }

        internal void UpdateWorkbook(DocumentSnapshot snapshot)
        {
            var session = _owner.Session;
            if (!ReferenceEquals(session, _bindingSession))
            {
                ResetRefresh();
                _bindingSession = session;
                _boundSources.Clear();
                UpdateChoices([], null);
                if (_open) LoadSelection();
            }
            Toggle.Requery();
            if (_refreshPlan is { } refresh && refresh.Revision != snapshot.Revision)
            {
                DiscardRefreshPreview(cancelRead: false);
                RefreshStatus = "工作簿已更新，请重新预览。";
            }
            if (!_open || snapshot.Document is not WorkbookDocument book) return;
            if (_preview is { } plan && plan.Revision != snapshot.Revision)
            {
                Invalidate();
                Status = "工作簿已更新，请重新预览。";
            }
            if (_connections != book.DataConnections)
            {
                var old = Selected?.Definition;
                UpdateChoices(book.DataConnections, old?.Id);
                if (old != Selected?.Definition) LoadSelection();
            }
            Requery();
        }

        private void UpdateChoices(ImmutableArray<WorkbookDataConnection> connections, Guid? selected)
        {
            _connections = connections;
            _options = ["新建连接", .. connections.Select(item => item.Definition.Name)];
            int index = connections.IndexOf(connections.FirstOrDefault(item => item.Definition.Id == selected)!);
            _updatingChoices = true;
            Notify(nameof(Options));
            _selection = index + 1;
            Notify(nameof(Selection));
            _updatingChoices = false;
            Steps.RefreshReferences();
            NotifyConnectionOptions();
            Notify(nameof(RefreshVisibility));
        }

        private void TogglePane()
        {
            if (_open) { Close(); return; }
            if (_owner.Session is not { } session) return;
            _owner._tools.Cleanup.Close();
            _owner._tools.ExternalLinks.Close();
            _owner._tools.Audit.Close();
            _open = true;
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            UpdateWorkbook(session.Snapshot);
            LoadSelection();
        }

        private void LoadSelection()
        {
            if (Selected is { Definition: var definition })
            {
                SetConnector(definition.Source.Connector);
                Name = definition.Name;
                _destinationSheet = definition.WorksheetId;
                Address = definition.Anchor.ToString();
                EncodingIndex = (int)definition.Source.Encoding;
                Header = definition.Source.FirstRowIsHeader;
                DelimiterIndex = definition.Source.TextDelimiter switch { ';' => 1, '\t' => 2, '|' => 3, _ => 0 };
                FormatIndex = definition.Source.Representation is { } type ? (int)type : DefaultFormat(Connector);
                SetSteps(definition.Steps);
                var binding = _boundSources.GetValueOrDefault(definition.Id);
                LoadSource(binding?.Connector == Connector ? binding : null);
            }
            else
            {
                SetConnector(WorkbookDataConnector.Csv);
                LoadSource(null);
                Name = "";
                EncodingIndex = 0;
                DelimiterIndex = 0;
                FormatIndex = 0;
                Header = true;
                UseAnchor();
                SetSteps([]);
            }
            Invalidate();
            Status = SourcePrompt();
            Notify(nameof(DestinationSheet));
            NotifyConnectionOptions();
            NotifySourceOptions();
        }

        private void SetConnector(WorkbookDataConnector connector) =>
            Set(ref _connector, Enumerable.Range(0, SourceKinds.Length).First(index => SourceKinds[index].Kind == connector), nameof(ConnectorIndex));

        private void LoadSource(SourceBinding? binding)
        {
            Location = binding?.Location ?? "";
            SourceSheet = binding?.Sheet ?? "";
            SourceRange = binding?.Range ?? "";
            Query = binding?.Query ?? "";
            Account = binding?.Account ?? "";
            Authentication = binding?.Authentication ?? 0;
            SetSecret(binding?.Secret ?? "");
            PrivacyGroup = binding?.PrivacyGroup ?? "";
        }

        private static int DefaultFormat(WorkbookDataConnector type) => type == WorkbookDataConnector.Http ? (int)WorkbookDataConnector.Json : 0;

        private string SourcePrompt() => SourceReady ? "可预览当前来源。" :
            TakesPath ? (Connector == WorkbookDataConnector.Folder ? "选择包含数据文件的文件夹。" : "选择要读取的本地文件。") :
            TakesUrl ? "输入数据源地址及所需凭据。" :
            Connector == WorkbookDataConnector.Database ? "此连接由 SDK 宿主提供数据库会话。" :
            Connector == WorkbookDataConnector.OleDb && !OperatingSystem.IsWindows() ? "OLE DB 需要 Windows 提供程序。" :
            "输入连接字符串和 SELECT 查询。";

        private void UseAnchor()
        {
            _destinationSheet = _owner._selectedSheet;
            Address = _owner._grid?.Anchor.ToString() ?? "A1";
            Notify(nameof(DestinationSheet));
            Invalidate();
        }

        private void Pick()
        {
            if (!CanWrite || !TakesPath || Window.GetWindow(_owner) is not { } window) return;
            if (Connector == WorkbookDataConnector.Folder)
            {
                var folder = new Microsoft.Win32.OpenFolderDialog { Title = "选择数据文件夹" };
                if (folder.ShowDialog(window) != true) return;
                Location = folder.FolderName;
            }
            else
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择数据源文件",
                    Filter = Connector switch
                    {
                        WorkbookDataConnector.Workbook => "工作簿|*.xlsx;*.xlsm;*.xlsb;*.xls;*.ods;*.jwork",
                        WorkbookDataConnector.Sqlite => "SQLite 数据库|*.sqlite;*.sqlite3;*.db",
                        _ => "数据文件|*.csv;*.tsv;*.txt;*.json;*.xml"
                    },
                    CheckFileExists = true
                };
                if (picker.ShowDialog(window) != true) return;
                var detected = WorkbookConnectorReader.ConnectorForFile(picker.FileName);
                if (detected != Connector && !(detected is { } kind && WorkbookDataConnections.IsTextualConnector(kind) &&
                    WorkbookDataConnections.IsTextualConnector(Connector)))
                {
                    Status = "请选择匹配的连接器和文件格式。";
                    return;
                }

                if (detected is { } actual && actual != Connector) SetConnector(actual);
                Location = picker.FileName;
            }
            if (Name.Trim().Length == 0) Name = Connector == WorkbookDataConnector.Folder ? SourceLabel : Path.GetFileNameWithoutExtension(Location);
            NotifySourceOptions();
            Status = SourcePrompt();
        }

        private static WorkbookDataInput CreateInput(SourceBinding binding)
        {
            switch (binding.Connector)
            {
                case WorkbookDataConnector.Folder:
                    return new WorkbookFolderDataInput(binding.Location);
                case WorkbookDataConnector.Workbook:
                    if (binding.Range.Length == 0) return new WorkbookFileDataInput(binding.Location, binding.Sheet);
                    string[] addresses = binding.Range.Split(':', StringSplitOptions.TrimEntries);
                    if (addresses.Length is < 1 or > 2 || !CellAddress.TryParse(addresses[0], out var first) ||
                        !CellAddress.TryParse(addresses[^1], out var last))
                        throw new InvalidDataException("来源区域请输入 A1 或 A1:D20 格式。");
                    return new WorkbookFileDataInput(binding.Location, binding.Sheet, new(first, last));
                case WorkbookDataConnector.Sqlite:
                    return new WorkbookSqliteDataInput(binding.Location, binding.Query);
                case WorkbookDataConnector.Odbc or WorkbookDataConnector.OleDb:
                    return new WorkbookDriverDataInput(binding.Secret, binding.Query);
                case WorkbookDataConnector.Http or WorkbookDataConnector.OData:
                    if (!Uri.TryCreate(binding.Location, UriKind.Absolute, out var address))
                        throw new InvalidDataException("请输入有效的 HTTP 或 HTTPS 数据源地址。");
                    return new WorkbookWebDataInput(address, binding.Authentication switch
                    {
                        1 => new AuthenticationHeaderValue("Bearer", binding.Secret.Trim()),
                        2 => new AuthenticationHeaderValue("Basic",
                            Convert.ToBase64String(Encoding.UTF8.GetBytes(binding.Account + ":" + binding.Secret))),
                        _ => null
                    });
                default:
                    return new WorkbookFileDataInput(binding.Location);
            }
        }

        private async Task PreviewAsync()
        {
            if (!CanWrite || !SourceReady || _owner.Session is not { } session) return;
            if (!CellAddress.TryParse(Address, out var address)) { Status = "请输入 A1 格式的加载位置。"; return; }

            var binding = CaptureSourceBinding();
            WorkbookDataInput input;
            try { input = CreateInput(binding); }
            catch (InvalidDataException error) { Status = error.Message; return; }
            catch (ArgumentException) { Status = "数据源地址或凭据格式无效。"; return; }

            if (!_owner.TryCommitPendingInput()) return;
            var snapshot = session.Snapshot;
            var request = CancellationTokenSource.CreateLinkedTokenSource(_owner.SessionLifetime);
            _reading = request;
            _preview = null;
            _previewView = 0;
            _previewBinding = null;
            AcceptDrift = false;
            Status = "正在读取和预览…";
            NotifyPreview();
            Requery();
            var source = new WorkbookDataSource(Connector, TakesPath ? SourceLabel : SourceNames[_connector],
                (WorksheetTextEncoding)EncodingIndex, ",;\t|"[DelimiterIndex], Header)
            {
                Representation = HasFormat ? Representation : null
            };
            var definition = new WorkbookDataConnectionDefinition(Selected?.Definition.Id ?? Guid.NewGuid(), Name.Trim(),
                source, _destinationSheet, address, _steps);
            try
            {
                WorkbookDataRefresh.ValidatePrivacy((WorkbookDocument)snapshot.Document, definition, RefreshPrivacy(definition.Id, binding));
                var plan = await WorkbookConnectorReader.PreviewAsync(session, snapshot, definition, input, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (_owner.Session != session || session.Snapshot.Revision != snapshot.Revision)
                {
                    Status = "工作簿已更新，请重新预览。";
                    return;
                }
                _preview = plan;
                _previewBinding = binding;
                Status = plan.CanApply ? "预览就绪。加载使用本次预览的数据。" : "修正预览中的问题后重试。";
            }
            catch (OperationCanceledException) { if (_open && _reading == request) Status = "已取消预览。"; }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or IOException or
                UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException or XmlException or NotSupportedException)
            {
                if (_open && _reading == request) Status = error.Message;
            }
            finally
            {
                if (_reading == request) { _reading = null; NotifyPreview(); Requery(); }
                request.Dispose();
            }
        }

        private void ApplyPreview()
        {
            if (!CanWrite || _preview is not { } plan || _previewBinding is not { } binding || _owner.Session is not { } session) return;
            try
            {
                if (!_owner.TryCommitPendingInput()) return;
                session.Execute(WorkbookDataConnections.PrepareApply(plan, AcceptDrift, "Desktop"));
                _boundSources[plan.Definition.Id] = binding;
                var workbook = (WorkbookDocument)session.Snapshot.Document;
                UpdateChoices(workbook.DataConnections, plan.Definition.Id);
                LoadSelection();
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
                _boundSources.Remove(item.Definition.Id);
                Selection = 0;
                Status = "连接已移除，已有单元格值保留。";
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException) { Status = error.Message; }
        }

        private void SetSteps(ImmutableArray<WorkbookDataStep> steps, int selected = 0)
        {
            _steps = steps;
            Steps.RefreshReferences();
            Steps.Load(selected, stepsChanged: true);
            Invalidate();
        }

        private void Invalidate()
        {
            _reading?.Cancel();
            _preview = null;
            _previewView = 0;
            _previewBinding = null;
            AcceptDrift = false;
            NotifyPreview();
            Requery();
        }

        private void NotifyPreview()
        {
            Notify(nameof(PreviewVisibility)); Notify(nameof(DriftVisibility)); Notify(nameof(ProgressVisibility));
            Notify(nameof(DriftSummary)); Notify(nameof(PreviewChoices)); Notify(nameof(PreviewView));
            Notify(nameof(ReferencePreviewVisibility)); Notify(nameof(ReferenceSummary));
            Steps.RefreshSchema();
            NotifyPreviewView();
        }

        private void NotifyPreviewView()
        {
            Notify(nameof(OutputSummary)); Notify(nameof(PreviewColumns)); Notify(nameof(PreviewRows));
            Notify(nameof(StepDetailVisibility)); Notify(nameof(PreviewSteps)); Notify(nameof(ErrorSummary)); Notify(nameof(IssuesVisibility));
        }

        private void NotifySourceOptions()
        {
            Notify(nameof(FileVisibility)); Notify(nameof(WorkbookVisibility)); Notify(nameof(WebVisibility));
            Notify(nameof(QueryVisibility)); Notify(nameof(HostVisibility)); Notify(nameof(PickText)); Notify(nameof(SourceLabel));
            NotifyCredentialOptions();
            NotifyFormatOptions();
        }

        private void NotifyCredentialOptions()
        {
            Notify(nameof(CredentialVisibility)); Notify(nameof(AccountVisibility)); Notify(nameof(CredentialLabel));
        }

        private void NotifyFormatOptions()
        {
            Notify(nameof(FormatVisibility)); Notify(nameof(EncodingVisibility)); Notify(nameof(HeaderVisibility)); Notify(nameof(DelimiterVisibility));
        }

        private void NotifyConnectionOptions()
        {
            Notify(nameof(SavedVisibility)); Notify(nameof(SavedSourceVersion)); Notify(nameof(AnchorReadOnly)); Notify(nameof(PreviewText));
            NotifyBinding();
        }

        private void Requery()
        {
            Toggle.Requery(); ChooseFile.Requery(); UseSelection.Requery(); Preview.Requery(); Apply.Requery(); Cancel.Requery(); Forget.Requery();
            Steps.Requery();
            RequeryRefresh();
        }

        internal void Close()
        {
            _open = false;
            if (!_scheduledRead) _refreshReading?.Cancel();
            LoadSource(null);
            Invalidate();
            Notify(nameof(IsOpen)); Notify(nameof(Visibility));
        }

        internal void ResetSession()
        {
            Close();
            ResetRefresh();
            _boundSources.Clear();
            _bindingSession = null;
            UpdateChoices([], null);
        }

        public void Dispose()
        {
            ResetSession();
            _refreshTimer.Tick -= ScheduleTick;
            BindCredential(null);
        }

        private static string DescribeIssue(WorkbookDataDiagnostic issue) =>
            (issue.Row > 0 ? $"第 {issue.Row} 行 · " : "") + (issue.Column.Length > 0 ? issue.Column + " · " : "") + issue.Message;
        private static string DescribeSchema(ImmutableArray<WorkbookDataColumn> schema) =>
            string.Join(" · ", schema.Select(column => $"{column.Name} [{TypeName(column.Type)}]"));
        private static string TypeName(WorkbookDataType? kind) => kind switch
        {
            WorkbookDataType.Number => "数值", WorkbookDataType.Text => "文本", WorkbookDataType.Boolean => "布尔",
            WorkbookDataType.Mixed => "混合", WorkbookDataType.Blank => "空值", _ => "无"
        };

        private sealed class SourceBinding(WorkbookDataConnector connector, string location, string sheet, string range, string query,
            string account, int authentication, string secret, string privacyGroup)
        {
            internal WorkbookDataConnector Connector { get; } = connector;
            internal string Location { get; } = location;
            internal string Sheet { get; } = sheet;
            internal string Range { get; } = range;
            internal string Query { get; } = query;
            internal string Account { get; } = account;
            internal int Authentication { get; } = authentication;
            internal string Secret { get; } = secret;
            internal string PrivacyGroup { get; } = privacyGroup;
        }
    }
}
