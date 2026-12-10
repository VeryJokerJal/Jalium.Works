using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class ReviewTasksPane : Control
{
    static ReviewTasksPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ReviewTasksPane),
        new FrameworkPropertyMetadata(typeof(ReviewTasksPane)));
}

internal sealed partial class RemoteFilesWorkspace
{
    private sealed partial class View
    {
        private async Task<bool> OpenReviewTasksAsync(CancellationToken token, Guid? reveal = null)
        {
            if (_http is not { } connection || _documents is not { } documents ||
                Window.GetWindow(_owner) is not WorksWindow window) return false;

            var client = new WorksReviewTaskClient(connection, _shareCredentials);
            await using var tasks = new ReviewTaskListView(client, reveal, token);
            var dialog = new ContentDialog
            {
                Title = "审阅任务", Content = new ReviewTasksPane { DataContext = tasks },
                Width = Math.Min(810, Math.Max(420, window.ActualWidth - 52)),
                PrimaryButtonText = "打开原修订", CloseButtonText = "关闭", IsPrimaryButtonEnabled = false
            };
            void EnableOpen(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(ReviewTaskListView.CanOpen)) dialog.IsPrimaryButtonEnabled = tasks.CanOpen;
            }
            tasks.PropertyChanged += EnableOpen;
            dialog.Opened += (_, _) => tasks.Refresh.Execute(null);
            using var closeWithWorkspace = token.Register(() => _ = _owner.Dispatcher.BeginInvoke(dialog.Hide));
            ContentDialogResult result;
            try { result = await window.ShowContentDialogAsync(dialog); }
            finally { tasks.PropertyChanged -= EnableOpen; }

            if (result == ContentDialogResult.Primary && tasks.Selected is { Task: var task })
                await OpenReviewRevisionAsync(documents, task.DocumentId, task.DocumentName, task.Source.Revision, token);
            return tasks.Revealed;
        }

        private async Task OpenReviewRevisionAsync(WorksDocumentClient documents, Guid document, string name, long revision,
            CancellationToken token, string? expectedSha256 = null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(OperationTimeout);
            var selected = await ReadStoredRevisionAsync(documents, document, revision, timeout.Token);
            if (expectedSha256 is not null && !string.Equals(selected.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("修订的内容摘要与签核记录不一致。");

            using var content = new MemoryStream((int)selected.Bytes);
            await DownloadVerifiedAsync(documents, document, selected, content, timeout.Token);
            await _owner._openHistorySnapshot(content, name, selected, timeout.Token);
        }

        private static async Task<RemoteDocumentVersion> ReadStoredRevisionAsync(WorksDocumentClient documents, Guid document,
            long revision, CancellationToken token)
        {
            var versions = await documents.ListVersionsAsync(document, after: revision - 1, limit: 1, token);
            if (versions.Versions.FirstOrDefault(version => version.Revision == revision) is not { } selected ||
                selected.Bytes is < 1 or > 96L * 1024 * 1024 || selected.Sha256 is not { Length: 64 })
                throw new InvalidDataException("找不到关联的有效文档修订。");
            return selected;
        }
    }
}

internal sealed class ReviewTaskListView : Bindable, IAsyncDisposable
{
    private readonly WorksReviewTaskClient _client;
    private readonly CancellationTokenSource _lifetime;
    private RemoteReviewTaskList? _page;
    private Guid? _reveal;
    private Task? _operation;
    private ReviewTaskRow? _selected;
    private int _scopeIndex, _stateIndex;
    private bool _busy;
    private string _status = "";

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewTaskListView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewTaskRow))]
    public ReviewTaskListView(WorksReviewTaskClient client, Guid? reveal, CancellationToken token)
    {
        _client = client;
        _reveal = reveal;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Refresh = Command(ct => LoadAsync(_page?.Offset ?? 0, ct));
        Previous = Command(ct => LoadAsync(_page!.PreviousOffset!.Value, ct), () => _page?.PreviousOffset is not null);
        Next = Command(ct => LoadAsync(_page!.NextOffset!.Value, ct), () => _page?.NextOffset is not null);
        ChangeState = Command(ChangeStateAsync, () => Selected is not null);
    }

    public string[] Scopes { get; } = ["全部任务", "分派给我", "由我创建"];
    public string[] States { get; } = ["全部状态", "待办", "已完成"];
    public int ScopeIndex { get => _scopeIndex; set => ChangeFilter(ref _scopeIndex, value, nameof(ScopeIndex)); }
    public int StateIndex { get => _stateIndex; set => ChangeFilter(ref _stateIndex, value, nameof(StateIndex)); }
    public ReviewTaskRow[] Rows { get; private set; } = [];
    public ReviewTaskRow? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Notify(nameof(SelectionVisibility));
            Notify(nameof(StateActionLabel));
            Requery();
        }
    }

    public bool Ready => !_busy;
    public bool CanOpen => Ready && Selected is not null;
    public bool Revealed { get; private set; }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string TaskRange => _page is null ? "" : _page.Total == 0 ? "0 项" : $"{_page.Offset + 1}–{_page.Offset + Rows.Length} / {_page.Total} 项";
    public string StateActionLabel => Selected?.Task.IsCompleted == true ? "重开任务" : "完成任务";
    public Visibility SelectionVisibility => UiState.Visible(Selected is not null);
    public Visibility EmptyVisibility => UiState.Visible(_page is { Tasks.IsEmpty: true });

    public WorksCommand Refresh { get; }
    public WorksCommand Previous { get; }
    public WorksCommand Next { get; }
    public WorksCommand ChangeState { get; }

    private WorksCommand Command(Func<CancellationToken, Task> action, Func<bool>? enabled = null) =>
        new(() => _operation = RunAsync(action), () => Ready && !_lifetime.IsCancellationRequested && (enabled?.Invoke() ?? true));

    private void ChangeFilter(ref int field, int value, string property)
    {
        if (!Ready || value is < 0 or > 2 || !Set(ref field, value, property)) return;
        _reveal = null;
        _operation = RunAsync(ct => LoadAsync(0, ct));
    }

    private async Task LoadAsync(int offset, CancellationToken token)
    {
        bool? completed = StateIndex switch { 1 => false, 2 => true, _ => null };
        var page = await _client.GetAsync((RemoteReviewTaskScope)ScopeIndex, completed, offset, _reveal, token);
        ShowPage(page);
    }

    private void ShowPage(RemoteReviewTaskList page)
    {
        Guid? current = _reveal ?? Selected?.Task.Id;
        bool revealing = _reveal.HasValue;
        _reveal = null;
        _page = page;
        Rows = [.. page.Tasks.Select(task => new ReviewTaskRow(task))];
        Notify(nameof(Rows));
        var match = Rows.FirstOrDefault(row => row.Task.Id == current);
        Selected = revealing ? match : match ?? Rows.FirstOrDefault();
        if (revealing)
        {
            Revealed = match is not null;
            if (!Revealed) Status = "此通知关联的任务已无法访问。";
        }
        Notify(nameof(TaskRange));
        Notify(nameof(EmptyVisibility));
    }

    private async Task ChangeStateAsync(CancellationToken token)
    {
        var current = Selected!.Task;
        var updated = await _client.SetStateAsync(current.DocumentId, current.Id, new(current.Version, !current.IsCompleted), token);
        await LoadAsync(_page?.Offset ?? 0, token);
        Status = updated.IsCompleted ? "任务已完成。" : "任务已重开。";
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        _busy = true;
        Status = "";
        Requery();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await action(timeout.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (WorksSdkException error) { Status = error.Diagnostic.Message; }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        { Status = "连接中断。可刷新任务后继续。"; }
        finally { _busy = false; Requery(); }
    }

    private void Requery()
    {
        Refresh.Requery();
        Previous.Requery();
        Next.Requery();
        ChangeState.Requery();
        Notify(nameof(Ready));
        Notify(nameof(CanOpen));
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        if (_operation is not null) await _operation;
        _lifetime.Dispose();
    }

    internal sealed record ReviewTaskRow(RemoteReviewTask Task)
    {
        public string Title => Task.Title;
        public string Document => Task.DocumentName;
        public string Workflow => Task.IsCompleted ? "已完成" : "待办";
        public string Assignment => $"负责人 {Task.Assignee} · 由 {Task.Creator} 分派";
        public string DueDate => Task.Due is { } due ? $"截止 {due:yyyy-MM-dd}" : "无截止日期";
        public string SourceLocation => $"修订 {Task.Source.Revision} · {Task.Source.Location}";
        public string SourceAuthor => Task.Source.Author;
        public string SourceExcerpt => Task.Source.Excerpt;
        public string AccessibleName => $"{Title}，{Document}，{Workflow}，{DueDate}";
    }
}
