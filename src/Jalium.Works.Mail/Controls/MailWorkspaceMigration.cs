using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private FrameworkElement? _migrationSurface;

    private void AttachMigration()
    {
        _migrationSurface = GetTemplateChild("PART_MigrationSurface") as FrameworkElement;
        if (_migrationSurface is not null) _migrationSurface.DataContext = _view.Migration;
    }

    private void DetachMigration()
    {
        _migrationSurface?.ClearValue(DataContextProperty);
        _migrationSurface = null;
    }

    /// <summary>Stages local files for inspection. Only an explicit start action writes to Archive.</summary>
    public async Task PreviewMigrationAsync(IEnumerable<string> files, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(files);
        var paths = files.Take(257).Select(Path.GetFullPath).ToArray();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        await ReadyAsync(linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        await _view.PreviewMigrationAsync(paths);
    }

    private sealed partial class MailView
    {
        public MigrationTools Migration { get; }
        public WorksCommand OpenMigration { get; }

        internal async Task PreviewMigrationAsync(string[]? paths)
        {
            if (Protection.IsOpen) throw new InvalidOperationException("请先关闭 S/MIME 面板。");
            if (Delegating) throw new InvalidOperationException("请先退出共享与委派，再打开归档。");
            if (Rules.IsOpen) throw new InvalidOperationException("请先完成收件规则编辑。");
            if (Migration.Busy) throw new InvalidOperationException("请等待当前迁移结束。");
            await FlushAsync(Token);
            Migration.Open(Session, paths);
        }

        private async Task<bool> LeaveMigrationAsync(string? id)
        {
            if (id is null) await RefreshAsync(Token);
            else if (!await RevealMessageAsync(id, Token)) return false;
            Migration.Close();
            Report("");
            _owner.FocusMailPart(id is null ? "OpenMigration" : "ExportEml");
            return true;
        }
    }

    private sealed record MigrationRow(string Name, string Location, string Detail, string Label, MailMigrationStatus? State, WorksCommand? Open)
    {
        public bool IsAdded => State == MailMigrationStatus.Imported;
        public bool IsDuplicate => State == MailMigrationStatus.Duplicate;
        public bool IsUnsupported => State == MailMigrationStatus.Unsupported;
        public bool IsError => State is MailMigrationStatus.Failed or MailMigrationStatus.Quarantined;
        public string AccessibleName => $"{Name}，{Location}，{Label}，{Detail}";
        public Visibility OpenVisibility => UiState.Visible(Open is not null);
        public Visibility DetailVisibility => UiState.Visible(Detail.Length > 0);
    }

    private sealed class MigrationTools : Bindable
    {
        private const int PageSize = 24;
        private readonly MailWorkspace _owner;
        private readonly Func<string?, Task<bool>> _leave;
        private MailWorkspaceSession? _session;
        private CancellationTokenSource? _run;
        private MailMigrationReport? _report;
        private string[] _paths = [];
        private int _page, _pages, _filter;
        private bool _busy;
        private string _notice = "", _progress = "";
        private readonly List<WorksCommand> _commands = [];

        internal MigrationTools(MailWorkspace owner, Func<string?, Task<bool>> leave)
        {
            _owner = owner;
            _leave = leave;
            Back = Command(() => _leave(null));
            Choose = Command(PickAsync);
            Start = Command(RunAsync, () => _paths.Length != 0);
            Clear = Command(() => { Stage([]); _owner.FocusMailPart("MigrationChoose"); return Task.CompletedTask; });
            Export = Command(ExportAsync, () => HasReport);
            Stop = new(() => _run?.Cancel());
            All = Filter(0); Added = Filter(1); Repeated = Filter(2); Issues = Filter(3);
            Previous = Page(-1); Next = Page(1);
        }

        public WorksCommand Back { get; }
        public WorksCommand Choose { get; }
        public WorksCommand Start { get; }
        public WorksCommand Stop { get; }
        public WorksCommand Clear { get; }
        public WorksCommand Export { get; }
        public WorksCommand All { get; }
        public WorksCommand Added { get; }
        public WorksCommand Repeated { get; }
        public WorksCommand Issues { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public bool IsOpen { get; private set; }
        public bool Busy => _run is not null;
        public bool HasReport => _report is not null;
        public int FilterColumns { get; private set; } = 4;
        internal void Resize(double width)
        {
            int columns = width >= 520 ? 4 : 2;
            if (columns == FilterColumns) return;
            FilterColumns = columns;
            Notify(nameof(FilterColumns));
        }
        public bool AllCurrent => _filter == 0;
        public bool AddedCurrent => _filter == 1;
        public bool RepeatedCurrent => _filter == 2;
        public bool IssuesCurrent => _filter == 3;
        public MigrationRow[] Rows { get; private set; } = [];
        public string Notice => _notice;
        public string Progress => _progress;
        public string MainTitle => Busy ? "正在迁移" : _report switch
        {
            { Cancelled: true } => "迁移已停止", { LimitReached: true } => "已达到报告上限",
            { } report when report.Failed + report.Quarantined + report.Unsupported > 0 =>
                $"{report.Failed + report.Quarantined + report.Unsupported} 项需要处理",
            not null => "迁移完成",
            _ => _paths.Length == 0 ? "迁移本地邮件" : $"已选 {_paths.Length} 个文件"
        };
        public string Intro => !HasReport ? "邮件将写入本地「归档」。不运行收件规则，不发送邮件，也不会更改原文件。" :
            _report!.LimitReached ? "本次最多处理 2,000 项。其余项目未读取，请拆分源归档。" :
            _report.Cancelled ? "已写入的邮件会保留。再次迁移时，已有邮件将自动跳过。" :
            Summary(_report);

        private static string Summary(MailMigrationReport report)
        {
            var lines = new List<string> { $"共 {report.Items.Length} 项", $"导入 {report.Imported} 项" };
            if (report.Duplicate > 0) lines.Add($"跳过 {report.Duplicate} 项重复邮件");
            if (report.Quarantined > 0) lines.Add($"隔离 {report.Quarantined} 项");
            if (report.Unsupported > 0) lines.Add($"{report.Unsupported} 项格式受限");
            if (report.Failed > 0) lines.Add($"{report.Failed} 项读写失败");
            return string.Join("，", lines) + "。";
        }
        public string StartLabel => HasReport ? "重新迁移" : "开始迁移";
        public string ChooseLabel => _paths.Length == 0 ? "选择文件" : "更换文件";
        public string PageLabel => $"第 {_page + 1} / {_pages} 页";
        public string AllLabel => $"全部  {_report?.Items.Length ?? 0}";
        public string AddedLabel => $"已导入  {_report?.Imported ?? 0}";
        public string RepeatedLabel => $"重复  {_report?.Duplicate ?? 0}";
        public string IssuesLabel => $"需处理  {(_report is null ? 0 : _report.Failed + _report.Unsupported + _report.Quarantined)}";
        public Visibility PanelVisibility => UiState.Visible(IsOpen);
        public Visibility IntroVisibility => UiState.Visible(_paths.Length == 0);
        public Visibility ToolsVisibility => UiState.Visible(!Busy);
        public Visibility ProgressVisibility => UiState.Visible(Busy);
        public Visibility ReadyVisibility => UiState.Visible(_paths.Length != 0 && !Busy);
        public Visibility ReportVisibility => UiState.Visible(HasReport && !Busy);
        public Visibility NoticeVisibility => UiState.Visible(Notice.Length != 0);
        public Visibility PagingVisibility => UiState.Visible(_pages > 1 && !Busy);
        public Visibility EmptyVisibility => UiState.Visible(HasReport && Rows.Length == 0 && !Busy);

        internal void Open(MailWorkspaceSession session, string[]? files)
        {
            _session = session;
            if (files is not null)
            {
                string[] targets = IsOpen && !HasReport ? [.. _paths, .. files] : files;
                if (targets.Length is 0 or > 256) throw new ArgumentException("一次可选择 1 至 256 个文件。");
                Stage(targets);
            }
            IsOpen = true;
            Refresh();
            _owner.FocusMailPart(_paths.Length == 0 ? "MigrationChoose" : HasReport ? "MigrationAll" : "MigrationStart");
        }

        internal void Close()
        {
            IsOpen = false;
            Changed(nameof(IsOpen), nameof(PanelVisibility));
        }

        private void Stage(string[] files)
        {
            _paths = files;
            _filter = _page = 0;
            _report = null;
            _notice = "";
            Refresh();
        }

        private Task PickAsync()
        {
            if (Window.GetWindow(_owner) is not { } window) return Task.CompletedTask;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要迁移的本地邮件", Multiselect = true,
                Filter = "邮件和归档|*.msg;*.pst;*.mbox;*.mbx;*.eml|Outlook 邮件与归档|*.msg;*.pst|MBOX 邮箱|*.mbox;*.mbx|EML 邮件|*.eml"
            };
            if (dialog.ShowDialog(window) == true)
            {
                if (dialog.FileNames.Length is 0 or > 256) throw new ArgumentException("一次可选择 1 至 256 个文件。");
                Stage(dialog.FileNames);
                _owner.FocusMailPart("MigrationStart");
            }
            return Task.CompletedTask;
        }

        private async Task RunAsync()
        {
            using var run = CancellationTokenSource.CreateLinkedTokenSource(_owner._lifetime.Token);
            _run = run;
            _progress = "正在检查第一个文件…";
            _page = _filter = 0;
            Refresh();
            _owner.FocusMailPart("MigrationStop");
            try
            {
                int count = 0;
                var progress = new Progress<MailMigrationItem>(item =>
                {
                    if (_owner._disposed || _run != run) return;
                    _progress = $"已处理 {++count} 项   ·   文件 {item.FileNumber} / {_paths.Length}   ·   {item.FileName}";
                    Notify(nameof(Progress));
                });
                _report = await _session!.MigrateArchivesAsync(_paths, progress, run.Token);
            }
            finally
            {
                _run = null;
                if (!_owner._disposed) Refresh();
            }
            if (!_owner._disposed) _owner.FocusMailPart("MigrationAll");
        }

        private async Task ExportAsync()
        {
            if (_report is not { } report) return;
            if (await _owner.SaveFileAsync("导出迁移报告", "邮件迁移报告.json", "JSON 文件|*.json",
                stream => report.WriteJsonAsync(stream, _owner._lifetime.Token))) SetNotice("已导出迁移报告。");
        }

        private WorksCommand Filter(int index) => Command(() =>
        {
            _filter = index;
            _page = 0;
            Refresh();
            return Task.CompletedTask;
        });

        private WorksCommand Page(int delta) => Command(() =>
        {
            _page += delta;
            Refresh();
            return Task.CompletedTask;
        }, () => _page + delta >= 0 && _page + delta < _pages);

        private WorksCommand Command(Func<Task> action, Func<bool>? canExecute = null)
        {
            var command = new WorksCommand(() => _ = ExecuteAsync(action), () => IsOpen && !_busy && (canExecute?.Invoke() ?? true));
            _commands.Add(command);
            return command;
        }

        private async Task ExecuteAsync(Func<Task> action)
        {
            if (_busy || _owner._disposed || !IsOpen) return;
            _busy = true;
            SetNotice("");
            foreach (var command in _commands) command.Requery();
            try { await action(); }
            catch (OperationCanceledException) when (_owner._disposed) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!_owner._disposed) SetNotice(error.Message);
            }
            finally
            {
                _busy = false;
                if (!_owner._disposed) foreach (var command in _commands) command.Requery();
            }
        }

        private void SetNotice(string notice)
        {
            _notice = notice;
            Changed(nameof(Notice), nameof(NoticeVisibility));
        }

        private void Refresh()
        {
            if (Busy) Rows = [];
            else if (_report is null)
            {
                _pages = (_paths.Length + PageSize - 1) / PageSize;
                Rows = _paths.Skip(_page * PageSize).Take(PageSize).Select((path, i) => new MigrationRow(
                    MailMime.SafeAttachmentName(Path.GetFileName(path), i), $"文件 {_page * PageSize + i + 1}", "",
                    Path.GetExtension(path).TrimStart('.').ToUpperInvariant(), null, null)).ToArray();
            }
            else
            {
                var selected = _report.Items.Where(item => _filter switch
                {
                    1 => item.Status == MailMigrationStatus.Imported,
                    2 => item.Status == MailMigrationStatus.Duplicate,
                    3 => item.Status is not (MailMigrationStatus.Imported or MailMigrationStatus.Duplicate),
                    _ => true
                }).ToArray();
                _pages = (selected.Length + PageSize - 1) / PageSize;
                Rows = selected.Skip(_page * PageSize).Take(PageSize).Select(ResultRow).ToArray();
            }
            Changed(nameof(IsOpen), nameof(PanelVisibility), nameof(IntroVisibility), nameof(ToolsVisibility), nameof(ProgressVisibility),
                nameof(Progress), nameof(ReadyVisibility), nameof(ReportVisibility), nameof(NoticeVisibility), nameof(Notice),
                nameof(PagingVisibility), nameof(EmptyVisibility), nameof(Rows), nameof(MainTitle), nameof(Intro), nameof(PageLabel),
                nameof(StartLabel), nameof(ChooseLabel), nameof(AllLabel), nameof(RepeatedLabel), nameof(AddedLabel), nameof(IssuesLabel),
                nameof(AllCurrent), nameof(RepeatedCurrent), nameof(AddedCurrent), nameof(IssuesCurrent));
            if (_owner.GetTemplateChild("PART_MigrationScroll") is ScrollViewer scroll) scroll.ScrollToVerticalOffset(0);
            foreach (var command in _commands) command.Requery();
        }

        private MigrationRow ResultRow(MailMigrationItem item)
        {
            string status = item.Status switch
            {
                MailMigrationStatus.Imported => "已导入", MailMigrationStatus.Duplicate => "重复",
                MailMigrationStatus.Quarantined => "已隔离", MailMigrationStatus.Unsupported => "格式受限", _ => "读写失败"
            };
            string position = $"文件 {item.FileNumber}   ·   第 {item.ItemNumber} 项";
            if (item.Locator.Length > 0) position += "   ·   " + item.Locator.Replace("offset=", "字节偏移 ").Replace("nid=", "节点 ");
            WorksCommand? open = item.MessageId is not { } id ? null : new(() => _ = ExecuteAsync(async () =>
            {
                if (!await _leave(id)) SetNotice("这封邮件已从本地邮箱移除。");
            }));
            return new(item.FileName, position, item.Detail, status, item.Status, open);
        }

        private void Changed(params string[] names) { foreach (var name in names) Notify(name); }
    }
}
