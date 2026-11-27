using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows.Input;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public static partial class TasksSdk
{
    public static ResourceDictionary CreateTheme() => WorksTheme.Load(typeof(TasksWorkspace), ThemeUri);
}

/// <summary>A lookless local task workspace. Supply the mailbox directory for linked messages.</summary>
[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TaskRepeat", Type = typeof(ComboBox))]
public sealed class TasksWorkspace : Control, IDisposable
{
    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath), typeof(string),
        typeof(TasksWorkspace), new PropertyMetadata(null, OnStorageChanged));
    public static readonly DependencyProperty OpenMailCommandProperty = DependencyProperty.Register(nameof(OpenMailCommand), typeof(ICommand),
        typeof(TasksWorkspace), new PropertyMetadata(null));
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(nameof(TemplateState), typeof(object),
        typeof(TasksWorkspace), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly View _view;
    private FrameworkElement? _surface;
    private ComboBox? _repeat;
    private bool _disposed;

    static TasksWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(TasksWorkspace), new FrameworkPropertyMetadata(typeof(TasksWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ListRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TaskRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SubtaskRow))]
    public TasksWorkspace()
    {
        _view = new(this, _lifetime.Token);
        SetValue(TemplateStateKey, _view);
        Loaded += Load;
        Unloaded += Unload;
    }

    public string? StoragePath { get => (string?)GetValue(StoragePathProperty); set => SetValue(StoragePathProperty, value); }
    public ICommand? OpenMailCommand { get => (ICommand?)GetValue(OpenMailCommandProperty); set => SetValue(OpenMailCommandProperty, value); }
    public object? TemplateState => GetValue(TemplateStateProperty);
    public event EventHandler<string>? MailRequested;

    public override void OnApplyTemplate()
    {
        CloseEditorPopups();
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_EditorSurface") as FrameworkElement;
        _repeat = GetTemplateChild("PART_TaskRepeat") as ComboBox;
        if (_surface is not null && !_disposed) _surface.DataContext = TemplateState;
    }

    public async Task<bool> OpenTaskAsync(Guid id, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        return await _view.RevealAsync(id, linked.Token);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= Load;
        Unloaded -= Unload;
        CloseEditorPopups();
        _surface?.ClearValue(DataContextProperty);
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void Load(object? sender, RoutedEventArgs e) => _ = _view.ExecuteAsync(() => _view.RefreshAsync(preserveEditor: true));
    private void Unload(object? sender, RoutedEventArgs e) => CloseEditorPopups();
    private void CloseEditorPopups() { if (_repeat is not null) _repeat.IsDropDownOpen = false; }

    private static void OnStorageChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var tasks = (TasksWorkspace)owner;
        if (tasks.IsLoaded && !tasks._disposed) tasks._view.ChangeStorage();
    }

    private string DirectoryPath => StoragePath is { Length: > 0 } path ? path : throw new InvalidOperationException("尚未配置本地待办目录。");

    private void OpenMail(string id)
    {
        if (OpenMailCommand is { } command && command.CanExecute(id)) command.Execute(id);
        MailRequested?.Invoke(this, id);
    }

    private sealed record ListRow(string Title, string Icon, bool IsCurrent, WorksCommand Open);
    private sealed record TaskRow(string Title, string Detail, string Icon, string AccessibleName, bool IsCurrent, WorksCommand Open);
    private sealed record SubtaskRow(string Title, string ToggleName, string RemoveName, bool Checked, bool CanToggle, WorksCommand Toggle, WorksCommand Remove)
    {
        public string Icon => Checked ? "\uE73E" : "\uE739";
    }

    private sealed class View : Bindable
    {
        private static readonly (TaskListKind? List, string Title, string Icon)[] Lists =
        [
            (TaskListKind.MyDay, "我的一天", "\uE706"), (TaskListKind.Open, "所有待办", "\uE9D5"),
            (TaskListKind.Scheduled, "已排期", "\uE787"), (TaskListKind.Overdue, "已逾期", "\uE7BA"),
            (null, "邮件旗标", "\uE7C1"), (TaskListKind.LinkedMail, "邮件关联", "\uE715"), (TaskListKind.Completed, "完成记录", "\uE73E")
        ];
        private const int PageSize = 60;
        private readonly TasksWorkspace _owner;
        private readonly CancellationToken _token;
        private TaskWorkspaceSnapshot _snapshot = new(0, []);
        private ImmutableArray<MailConversationItem> _flagged = [];
        private WorkTask? _item;
        private MailConversationItem? _mail;
        private ImmutableArray<TaskSubtask> _subtasks = [];
        private TaskListKind? _list = TaskListKind.Open;
        private bool _busy, _new, _confirmDelete, _reloadStorage;
        private int _page, _resultCount, _repeatIndex;
        private string _query = "", _status = "", _title = "", _date = "", _time = "", _zone = "", _interval = "1", _reminder = "", _notes = "", _subtask = "";

        internal View(TasksWorkspace owner, CancellationToken token)
        {
            _owner = owner;
            _token = token;
            New = new(() => Select(null, null, composing: true), () => !_busy);
            Refresh = Command(() => RefreshAsync());
            Save = Command(SaveAsync, () => _new || _item is not null);
            Restore = new(() => Select(_item, _mail), () => !_busy);
            ToggleCompleted = Command(ToggleCompletionAsync, () => _item is not null);
            ToggleDay = Command(ToggleMyDayAsync, () => _item is { IsCompleted: false });
            AddSubtask = new(AddChecklistItem, () => !_busy && (_item is not null || _new));
            MakeTask = Command(MakeTaskAsync, () => _mail is not null);
            OpenMail = new(() => { if ((_item?.SourceMessageId ?? _mail?.Item.Id) is { } id) owner.OpenMail(id); });
            Delete = new(() => Confirm(true), () => !_busy && _item is not null);
            CancelDelete = new(() => Confirm(false));
            ConfirmDelete = Command(DeleteAsync, () => _item is not null && _confirmDelete);
            Previous = new(() => { _page--; Refilter(); }, () => _page > 0);
            Next = new(() => { _page++; Refilter(); }, () => (_page + 1) * PageSize < _resultCount);
            Refilter();
        }

        public WorksCommand New { get; }
        public WorksCommand Refresh { get; }
        public WorksCommand Save { get; }
        public WorksCommand Restore { get; }
        public WorksCommand ToggleCompleted { get; }
        public WorksCommand ToggleDay { get; }
        public WorksCommand AddSubtask { get; }
        public WorksCommand MakeTask { get; }
        public WorksCommand OpenMail { get; }
        public WorksCommand Delete { get; }
        public WorksCommand CancelDelete { get; }
        public WorksCommand ConfirmDelete { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public ListRow[] ListsView { get; private set; } = [];
        public TaskRow[] Rows { get; private set; } = [];
        public SubtaskRow[] Subtasks { get; private set; } = [];
        public string Heading => Lists.First(item => item.List == _list).Title;
        public string Count => $"{_resultCount} 项";
        public string PageLabel => $"{_page + 1} / {(_resultCount + PageSize - 1) / PageSize}";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Query { get => _query; set { if (Set(ref _query, value ?? "")) { _page = 0; Refilter(); } } }
        public string Title { get => _title; set => Set(ref _title, value ?? ""); }
        public string Date { get => _date; set => Set(ref _date, value ?? ""); }
        public string Time { get => _time; set => Set(ref _time, value ?? ""); }
        public string Zone { get => _zone; set => Set(ref _zone, value ?? ""); }
        public string Interval { get => _interval; set => Set(ref _interval, value ?? ""); }
        public string Reminder { get => _reminder; set => Set(ref _reminder, value ?? ""); }
        public string Notes { get => _notes; set => Set(ref _notes, value ?? ""); }
        public string Subtask { get => _subtask; set => Set(ref _subtask, value ?? ""); }
        public int RepeatIndex { get => _repeatIndex; set => Set(ref _repeatIndex, value); }
        public Visibility EmptyList => UiState.Visible(Rows.Length == 0);
        public Visibility Pagination => UiState.Visible(_resultCount > PageSize);
        public Visibility EmptyDetails => UiState.Visible(!_new && _item is null && _mail is null);
        public Visibility TaskDetails => UiState.Visible(_new || _item is not null);
        public Visibility MailDetails => UiState.Visible(_mail is not null);
        public Visibility TaskActions => UiState.Visible(_item is not null);
        public Visibility Linked => UiState.Visible(_item?.SourceMessageId is not null);
        public Visibility DeleteConfirmation => UiState.Visible(_confirmDelete && _item is not null);
        public Visibility HistoryVisibility => UiState.Visible(_item is { History.IsEmpty: false });
        public string EditorHeading => _item?.Definition.Title ?? "新建待办";
        public string EditorMeta => _new ? "设定任务与截止时间" : _item is { } task ? Describe(task) : "";
        public string CompletionLabel => _item?.IsCompleted == true ? "恢复待办" : "标为完成";
        public string DayLabel => _item?.MyDay == Today ? "移出我的一天" : "加入我的一天";
        public string MailTitle => _mail is { } message ? Subject(message) : "";
        public string MailDetail => _mail is { } message ? string.Join(" · ", message.Message.From.Select(item => item.Name.Length > 0 ? item.Name : item.Address)) : "";
        public string History => _item is { } task ? string.Join('\n', task.History.Reverse().Take(15).Select(value =>
            value.Due is { } due ? $"{due.Local:yyyy-MM-dd HH:mm} · {value.Title}" : $"{value.CompletedAt.ToLocalTime():yyyy-MM-dd HH:mm} · {value.Title}")) : "";

        private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);
        private string LocalZone => TimeZoneInfo.Local.Id;

        internal async Task ExecuteAsync(Func<Task> action)
        {
            if (_busy || _owner._disposed) return;
            _busy = true;
            Requery();
            try { await action(); }
            catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
            catch (MailRevisionException) { Status = "待办已在另一入口更新。刷新后重试。"; }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or KeyNotFoundException)
            { Status = error.Message; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { Status = "待办操作未完成，请检查本地存储或字段。"; }
            finally
            {
                _busy = false;
                Requery();
                if (_reloadStorage) { _reloadStorage = false; ChangeStorage(); }
            }
        }

        internal void ChangeStorage()
        {
            if (_owner._disposed) return;
            if (_busy) { _reloadStorage = true; return; }
            _ = ExecuteAsync(async () =>
            {
                _snapshot = new(0, []);
                _flagged = [];
                Select(null, null);
                await RefreshAsync();
            });
        }

        internal async Task<bool> RevealAsync(Guid id, CancellationToken token)
        {
            var path = _owner.DirectoryPath;
            var snapshot = await (await TasksSdk.OpenAsync(path, token)).SnapshotAsync(token);
            if (_owner.StoragePath != path || _owner._disposed) return false;
            if (snapshot.Tasks.FirstOrDefault(task => task.Id == id) is not { } item) return false;
            _snapshot = snapshot;
            _list = item.IsCompleted ? TaskListKind.Completed : TaskListKind.Open;
            _page = 0;
            Query = "";
            Select(item, null);
            return true;
        }

        internal async Task RefreshAsync(bool preserveEditor = false)
        {
            var path = _owner.DirectoryPath;
            var session = await TasksSdk.OpenAsync(path, _token);
            var snapshot = await session.SnapshotAsync(_token);
            var flagged = _list is null && File.Exists(Path.Combine(path, "mailbox.json"))
                ? await (await MailSdk.OpenWorkspaceAsync(path, _token)).GetFlaggedAsync(_token) : [];
            if (_owner.StoragePath != path) return;
            _snapshot = snapshot;
            _flagged = flagged;
            if (_new || preserveEditor && _item is { } known && Find(known.Id)?.Revision == known.Revision) Refilter();
            else Select(_item is { } item ? Find(item.Id) : null, _list is null && _mail is { } mail ? _flagged.FirstOrDefault(value => value.Item.Id == mail.Item.Id) : null);
        }

        private async Task SwitchAsync(TaskListKind? list)
        {
            _list = list;
            _page = 0;
            Query = "";
            await RefreshAsync(preserveEditor: true);
        }

        private void Refilter()
        {
            ListsView = [.. Lists.Select(list => new ListRow(list.Title, list.Icon, _list == list.List, Command(() => SwitchAsync(list.List))))];
            TaskRow[] result;
            if (_list is { } list)
            {
                try { result = [.. TasksSdk.Query(_snapshot, list, DateTimeOffset.UtcNow, LocalZone, Query).Select(Row)]; }
                catch (InvalidDataException) { result = []; }
            }
            else
            {
                result = [.. _flagged.Where(mail => Subject(mail).Contains(Query, StringComparison.OrdinalIgnoreCase)).Select(mail =>
                {
                    var task = _snapshot.Tasks.FirstOrDefault(value => value.SourceMessageId == mail.Item.Id);
                    string subject = Subject(mail);
                    return new TaskRow(subject, task is null ? "加旗标的本地邮件" : Describe(task), "\uE7C1", $"旗标邮件 {subject}",
                        _mail?.Item.Id == mail.Item.Id || task is not null && task.Id == _item?.Id, new(() => Select(task, task is null ? mail : null), () => !_busy));
                })];
            }
            _resultCount = result.Length;
            _page = Math.Min(_page, Math.Max(0, (_resultCount - 1) / PageSize));
            Rows = [.. result.Skip(_page * PageSize).Take(PageSize)];
            NotifyMany(nameof(ListsView), nameof(Rows), nameof(Heading), nameof(Count), nameof(EmptyList), nameof(Pagination), nameof(PageLabel));
            Requery();
        }

        private TaskRow Row(WorkTask value) => new(value.Definition.Title, Describe(value), value.IsCompleted ? "\uE73E" : "\uE9D5",
            $"打开待办 {value.Definition.Title}", value.Id == _item?.Id, new(() => Select(value, null), () => !_busy));

        private void Select(WorkTask? item, MailConversationItem? mail, bool composing = false)
        {
            _owner.CloseEditorPopups();
            _item = item;
            _mail = mail;
            _new = composing;
            _confirmDelete = false;
            _subtasks = item?.Definition.Subtasks ?? [];
            Title = item?.Definition.Title ?? "";
            Date = item?.Due?.Local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
            Time = item?.Due?.Local.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
            Zone = item?.Due?.Zone ?? LocalZone;
            var rule = item?.Definition.Repeat;
            RepeatIndex = rule is null ? 0 : (int)rule.Frequency + 1;
            Interval = (rule?.Interval ?? 1).ToString(CultureInfo.InvariantCulture);
            Reminder = item?.Definition.ReminderMinutes?.ToString(CultureInfo.InvariantCulture) ?? "";
            Notes = item?.Definition.Notes ?? "";
            Subtask = "";
            RefreshEditorState();
            Refilter();
        }

        private void RefreshEditorState()
        {
            Subtasks = [.. _subtasks.Select(value =>
            {
                bool complete = _item?.CompletedSubtasks.Contains(value.Id) == true;
                return new SubtaskRow(value.Title, $"{(complete ? "恢复" : "完成")}子任务 {value.Title}", $"移除子任务 {value.Title}", complete,
                    _item is { IsCompleted: false } task && task.Definition.Subtasks.Any(item => item.Id == value.Id),
                    Command(() => ToggleSubtaskAsync(value.Id)), new(() =>
                    {
                        _subtasks = _subtasks.Remove(value);
                        RefreshEditorState();
                    }, () => !_busy));
            })];
            NotifyMany(nameof(Subtasks), nameof(EmptyDetails), nameof(TaskDetails), nameof(MailDetails), nameof(TaskActions),
                nameof(Linked), nameof(DeleteConfirmation), nameof(HistoryVisibility), nameof(EditorHeading), nameof(EditorMeta),
                nameof(CompletionLabel), nameof(DayLabel), nameof(MailTitle), nameof(MailDetail), nameof(History));
            Requery();
        }

        private void AddChecklistItem()
        {
            var title = Subtask.Trim();
            if (title.Length == 0) { Status = "输入子任务名称。"; return; }
            if (_subtasks.Length == 100) { Status = "单项待办可包含最多 100 个子任务。"; return; }
            _subtasks = _subtasks.Add(new(Guid.NewGuid(), title));
            Subtask = "";
            RefreshEditorState();
        }

        private TaskDefinition ReadDefinition()
        {
            CalendarWallTime? start = null;
            CalendarRecurrence? repeat = null;
            if (!string.IsNullOrWhiteSpace(Date))
            {
                if (!DateOnly.TryParseExact(Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    throw new InvalidDataException("截止日期格式为 YYYY-MM-DD。");
                var time = new TimeOnly(17, 0);
                if (!string.IsNullOrWhiteSpace(Time) && !TimeOnly.TryParseExact(Time.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
                    throw new InvalidDataException("截止时间格式为 HH:mm。");
                var local = date.ToDateTime(time);
                start = _item is { Due: { } due } && DateOnly.FromDateTime(due.Local) == date && due.Local.Hour == time.Hour &&
                    due.Local.Minute == time.Minute && due.Zone == Zone.Trim() ? _item.Definition.Start :
                    CalendarWallTime.Resolve(local, Zone.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(Time)) throw new InvalidDataException("设置时间前需要填写日期。");

            if (RepeatIndex > 0)
            {
                if (RepeatIndex > 4 || !int.TryParse(Interval.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int interval) || interval is < 1 or > 366)
                    throw new InvalidDataException("重复间隔应为 1–366。");
                var frequency = (CalendarFrequency)(RepeatIndex - 1);
                repeat = _item?.Definition.Repeat is { } original && frequency == original.Frequency && interval == original.Interval
                    ? original : new(frequency, interval);
                if (_item is { Due: { } current } recurring && !TaskValidation.SameRule(repeat, recurring.Definition.Repeat) && start == recurring.Definition.Start)
                    start = current;
            }
            else if (_item is { Due: { } current } recurring && recurring.Definition.Repeat is not null && start == recurring.Definition.Start) start = current;
            int? minutes = null;
            if (!string.IsNullOrWhiteSpace(Reminder))
            {
                if (!int.TryParse(Reminder.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int lead) || lead is < 0 or > 10_080)
                    throw new InvalidDataException("提醒分钟数应为 0–10080。");
                minutes = lead;
            }
            return new(Title.Trim(), start, repeat, minutes, Notes) { Subtasks = _subtasks };
        }

        private async Task SaveAsync()
        {
            if (!_new && _item is null) return;
            var definition = ReadDefinition();
            var session = await ConnectAsync();
            var result = _item is { } item ? await session.UpdateAsync(item.Id, item.Revision, definition, _token) : await session.CreateAsync(definition, _token);
            if (_new) { _list = TaskListKind.Open; _page = 0; Query = ""; }
            _snapshot = await session.SnapshotAsync(_token);
            Select(result, null);
            Status = "待办已保存。";
        }

        private async Task ToggleCompletionAsync()
        {
            if (_item is not { } item) return;
            var session = await ConnectAsync();
            var result = await session.SetCompletedAsync(item.Key, item.Revision, !item.IsCompleted, _token);
            _snapshot = await session.SnapshotAsync(_token);
            Select(result, null);
            Status = item.IsCompleted ? "已恢复待办。" : result.IsCompleted ? "待办已完成。" : "本次已完成，已生成下一次待办。";
        }

        private async Task ToggleMyDayAsync()
        {
            if (_item is not { } item) return;
            var session = await ConnectAsync();
            var date = item.MyDay == Today ? (DateOnly?)null : Today;
            _item = await session.SetMyDayAsync(item.Id, item.Revision, date, _token);
            _snapshot = await session.SnapshotAsync(_token);
            RefreshEditorState();
            Refilter();
            Status = date.HasValue ? "已加入我的一天。" : "已移出我的一天。";
        }

        private async Task ToggleSubtaskAsync(Guid id)
        {
            if (_item is not { } item || !item.Definition.Subtasks.Any(subtask => subtask.Id == id)) return;
            var session = await ConnectAsync();
            _item = await session.SetSubtaskCompletedAsync(item.Key, item.Revision, id, !item.CompletedSubtasks.Contains(id), _token);
            _snapshot = await session.SnapshotAsync(_token);
            RefreshEditorState();
            Refilter();
        }

        private async Task MakeTaskAsync()
        {
            if (_mail is not { } mail) return;
            var session = await ConnectAsync();
            var linked = await session.EnsureMailTaskAsync(mail, _token);
            _snapshot = await session.SnapshotAsync(_token);
            Select(linked, null);
            Status = "已关联邮件和待办。";
        }

        private void Confirm(bool visible)
        {
            _confirmDelete = visible;
            ConfirmDelete.Requery();
            Notify(nameof(DeleteConfirmation));
        }

        private async Task DeleteAsync()
        {
            if (_item is not { } item) return;
            var session = await ConnectAsync();
            await session.DeleteAsync(item.Id, item.Revision, _token);
            _snapshot = await session.SnapshotAsync(_token);
            Select(null, null);
            Status = "已删除待办。";
        }

        private Task<TaskWorkspaceSession> ConnectAsync() => TasksSdk.OpenAsync(_owner.DirectoryPath, _token);
        private WorkTask? Find(Guid id) => _snapshot.Tasks.FirstOrDefault(value => value.Id == id);
        private WorksCommand Command(Func<Task> action, Func<bool>? enabled = null) => new(() => _ = ExecuteAsync(action), () => !_busy && (enabled?.Invoke() ?? true));

        private void Requery()
        {
            foreach (var command in new[] { New, Refresh, Save, Restore, ToggleCompleted, ToggleDay, AddSubtask, MakeTask, Delete, ConfirmDelete, Previous, Next }) command.Requery();
            foreach (var row in ListsView) row.Open.Requery();
            foreach (var row in Rows) row.Open.Requery();
            foreach (var row in Subtasks) { row.Toggle.Requery(); row.Remove.Requery(); }
        }

        private void NotifyMany(params string[] names) { foreach (var name in names) Notify(name); }

        private static string Subject(MailConversationItem mail) => string.IsNullOrWhiteSpace(mail.Message.Subject) ? "无主题邮件" : mail.Message.Subject;

        private static string Describe(WorkTask item)
        {
            string state = item.IsCompleted ? "已完成" : item.Definition.Repeat is null ? "待处理" : "重复待办";
            string due = item.Due is { } dueTime ? $" · {dueTime.Local:MM-dd HH:mm} {dueTime.Zone}" : "";
            string subtasks = item.Definition.Subtasks.Length == 0 ? "" : $" · {item.CompletedSubtasks.Length}/{item.Definition.Subtasks.Length} 子任务";
            return state + due + subtasks;
        }
    }
}
