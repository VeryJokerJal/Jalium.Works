using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ExternalLinkTools : Bindable, IDisposable
    {
        private readonly ExcelEditor _owner;
        private ImmutableArray<WorkbookExternalLink> _links = [];
        private ImmutableArray<string> _choices = [];
        private CancellationTokenSource? _query, _read;
        private WorkbookExternalLinkReport? _report;
        private bool _open, _breaking;
        private int _selected = -1;
        private string _draft = "", _notice = "";

        internal ExternalLinkTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane);
            Migrate = new(() => Change(new ChangeWorkbookExternalLinkTarget(Selected!.Id, Draft.Trim()), "已更新路径。旧缓存标记为陈旧。"),
                () => CanWrite && !string.IsNullOrWhiteSpace(Draft) && Draft.Trim() != Selected?.Target);
            RefreshFromFile = new(() => _ = RefreshAsync(), () => CanWrite);
            MarkUnavailable = new(() => Change(new RefreshWorkbookExternalLink(Selected!.Id, null),
                "已标记来源不可用。保留上一版本的缓存。"), () => CanWrite && Selected?.State != WorkbookExternalLinkState.Unavailable);
            RequestBreak = new(() => SetBreaking(true), () => CanWrite);
            CancelBreak = new(() => SetBreaking(false));
            ConfirmBreak = new(() => Change(new BreakWorkbookExternalLink(Selected!.Id), "链接已断开。可使用撤销恢复。"),
                () => CanWrite && _breaking);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Migrate { get; }
        public WorksCommand RefreshFromFile { get; }
        public WorksCommand MarkUnavailable { get; }
        public WorksCommand RequestBreak { get; }
        public WorksCommand CancelBreak { get; }
        public WorksCommand ConfirmBreak { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility LinkVisibility => UiState.Visible(Selected is not null);
        public Visibility BreakVisibility => UiState.Visible(_breaking);
        public bool TargetReadOnly => !CanWrite;
        public ImmutableArray<string> Choices => _choices;
        public string Draft { get => _draft; set { if (Set(ref _draft, value ?? "")) Migrate.Requery(); } }
        public string Notice { get => _notice; private set => Set(ref _notice, value); }
        public int Index
        {
            get => _selected;
            set
            {
                if (value < -1 || value >= _links.Length || !Set(ref _selected, value)) return;
                _read?.Cancel();
                SetBreaking(false);
                UpdateSelection();
            }
        }
        public string Source => Selected?.Target ?? "此链接类型仅可随原始文件保留。";
        public string State => Selected?.State switch
        {
            WorkbookExternalLinkState.Verified => "已读取来源版本",
            WorkbookExternalLinkState.Stale => "已迁移 · 旧缓存",
            WorkbookExternalLinkState.Unavailable => "来源不可用 · 旧缓存",
            WorkbookExternalLinkState.Unsupported => "不支持的链接类型",
            _ => "离线缓存 · 未校验"
        };
        public string Version => Selected?.SourceVersion ?? "来源版本未知";
        public string Observation => Selected?.ObservedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "无刷新记录";
        public string Cache => Selected?.CachedFrom is { } previous && previous != Selected.Target
            ? $"缓存来自 {previous}" : $"已缓存 {Selected?.Sheets.Length ?? 0} 张工作表";
        public string Dependencies
        {
            get
            {
                if (Selected is not { } link) return "当前工作簿没有外部链接。";
                if (_report is not { } report) return "正在查找跨工作簿引用…";
                var uses = report.Dependencies.Where(dependency => dependency.LinkId == link.Id).ToArray();
                var preview = uses.Take(8).Select(dependency =>
                {
                    string label = dependency.FormulaCell is { } cell && dependency.WorksheetId is { } sheetId
                        ? (_owner._workbook?.Sheets.FirstOrDefault(sheet => sheet.Id == sheetId)?.Name ?? "工作表") + "!" + cell
                        : _owner._workbook?.DefinedNames.FirstOrDefault(name => name.Id == dependency.DefinedNameId)?.Name ?? "名称";
                    return $"{label}  →  {dependency.SourceSheet}!{dependency.Range}";
                });
                return (report.DependencySearchLimited ? "至少 " : "") + $"{uses.Length} 条直接引用" +
                    (uses.Length > 0 ? "\n" + string.Join("\n", preview) : "") + (uses.Length > 8 ? "\n…" : "");
            }
        }

        private WorkbookExternalLink? Selected => _selected >= 0 && _selected < _links.Length ? _links[_selected] : null;
        private bool CanWrite => _open && _read is null && _owner.CanEditStructure &&
            Selected is { Target: not null, State: not WorkbookExternalLinkState.Unsupported };

        private void TogglePane()
        {
            if (_open) { Close(); return; }
            _owner._tools.DataConnections.Close();
            _open = true;
            Notify(nameof(IsOpen)); Notify(nameof(Visibility));
            Notice = "仅使用已保存的缓存。刷新时需要选择来源文件。";
            UpdateWorkbook();
        }

        internal void UpdateWorkbook()
        {
            if (!_open || _owner.Session is null || _owner._workbook is not { } workbook) return;
            Guid? previous = Selected?.Id;
            var old = Selected;
            _links = workbook.ExternalLinks;
            _choices = _links.Select((entry, index) =>
            {
                string title = entry.Target ?? "原文件中的外部对象";
                int slash = Math.Max(title.LastIndexOf('/'), title.LastIndexOf('\\'));
                if (slash >= 0) title = title[(slash + 1)..];
                return $"[{index + 1}]  {title}";
            }).ToImmutableArray();
            int index = _links.IndexOf(_links.FirstOrDefault(entry => entry.Id == previous)!);
            Notify(nameof(Choices));
            _selected = index >= 0 ? index : _links.IsEmpty ? -1 : 0;
            Notify(nameof(Index));
            UpdateSelection(reloadDraft: old != Selected);
            _query?.Cancel();
            var query = new CancellationTokenSource();
            _query = query;
            _report = null;
            Notify(nameof(Dependencies));
            _ = ReadDependenciesAsync(workbook, query);
        }

        private async Task ReadDependenciesAsync(WorkbookDocument workbook, CancellationTokenSource query)
        {
            try
            {
                var report = await Task.Run(() => new WorkbookCalculation(workbook).InspectExternalLinks(query.Token), query.Token);
                if (_query == query && !query.IsCancellationRequested)
                {
                    _report = report;
                    Notify(nameof(Dependencies));
                }
            }
            catch (OperationCanceledException) { }
            finally { if (_query == query) _query = null; query.Dispose(); }
        }

        private void UpdateSelection(bool reloadDraft = true)
        {
            if (reloadDraft) Draft = Selected?.Target ?? "";
            Notify(nameof(LinkVisibility)); Notify(nameof(Source)); Notify(nameof(State)); Notify(nameof(Version));
            Notify(nameof(Observation)); Notify(nameof(Cache)); Notify(nameof(Dependencies));
            Requery();
        }

        private void SetBreaking(bool value)
        {
            if (Set(ref _breaking, value)) Notify(nameof(BreakVisibility));
            ConfirmBreak.Requery();
        }

        internal void Requery()
        {
            Notify(nameof(TargetReadOnly));
            Migrate.Requery(); RefreshFromFile.Requery(); MarkUnavailable.Requery(); RequestBreak.Requery(); ConfirmBreak.Requery();
        }

        private void Change(DocumentEdit edit, string success)
        {
            if (!CanWrite || _owner.Session is not { } session) return;
            try { _owner.CommitPendingInput(); session.Execute(edit, "Desktop"); SetBreaking(false); Notice = success; }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            { Notice = error.Message; }
        }

        private async Task RefreshAsync()
        {
            if (!CanWrite || Selected is not { } link || _owner.Session is not { } session ||
                Window.GetWindow(_owner) is not { } window) return;
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择外部工作簿 · 更新链接及缓存",
                Filter = $"工作簿|{WorkbookPackageFormat.OpenFilePatterns};*.jwork",
                CheckFileExists = true
            };
            if (picker.ShowDialog(window) != true) return;
            if (_owner.Session != session || Selected?.Id != link.Id) return;
            _owner.CommitPendingInput();
            var snapshot = session.Snapshot;
            var request = CancellationTokenSource.CreateLinkedTokenSource(_owner.SessionLifetime);
            _read = request;
            Notice = "正在读取所选文件…";
            Requery();
            try
            {
                string file = Path.GetFullPath(picker.FileName);
                var observation = await WorksSourceAccess.ReadAsync(session, snapshot, link.Id, WorksSourceKind.WorkbookLink,
                    SourceTarget.FromFile(file), token => Task.Run(() => ReadFileAsync(file, token), token), request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (_owner.Session != session || Selected?.Id != link.Id || !_owner.RequireSingleWorksheet()) return;
                session.Execute(new EditCommand(Guid.NewGuid(), session.Snapshot.Document.Id, snapshot.Revision, "local",
                    new EditBatch([new ChangeWorkbookExternalLinkTarget(link.Id, new Uri(file).AbsoluteUri),
                        new RefreshWorkbookExternalLink(link.Id, observation)]), "Desktop"));
                Notice = "已更新本地来源及缓存。";
            }
            catch (OperationCanceledException) { if (_open && _read == request) Notice = "已取消读取。保留上一版本的缓存。"; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or WorksSdkException or ArgumentException)
            {
                if (!request.IsCancellationRequested) Notice = "刷新失败，保留上一版本。 " + error.Message;
            }
            finally
            {
                if (_read == request) { _read = null; Requery(); }
                request.Dispose();
            }
        }

        private static async Task<WorkbookExternalLinkSnapshot> ReadFileAsync(string file, CancellationToken token)
        {
            if (DocumentStore.FindFormatForPath(file) is not { } format ||
                !format.IsWorkbookPackage() && format is not (DocumentFormat.Xlsb or DocumentFormat.Works))
                throw new InvalidDataException("请选择 Excel 或 JWORK 工作簿。");
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            int length = input.Length is > 0 and <= 96L * 1024 * 1024 ? (int)input.Length :
                throw new InvalidDataException("所选工作簿超出 96 MB 预算。");
            byte[] bytes = new byte[length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (input.ReadByte() != -1) throw new InvalidDataException("读取时工作簿长度发生变化。");
            using var stream = new MemoryStream(bytes, writable: false);
            await using var source = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions(Path.GetFileName(file), ReadOnly: true), token)
                .ConfigureAwait(false);
            string version = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
            return ExcelSdk.CaptureExternalLinkSnapshot(ExcelSdk.GetDocument(source), version, DateTimeOffset.UtcNow, token);
        }

        internal void Close()
        {
            _open = false;
            _query?.Cancel();
            _read?.Cancel();
            _links = [];
            _choices = [];
            _selected = -1;
            _report = null;
            SetBreaking(false);
            Notify(nameof(IsOpen)); Notify(nameof(Visibility)); Notify(nameof(Choices)); Notify(nameof(Index));
            UpdateSelection();
        }

        public void Dispose() => Close();
    }
}
