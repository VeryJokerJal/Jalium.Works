using System.Globalization;
using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class SharedReviewWorkspace
{
    private sealed record TaskOrigin(long Revision, RemoteReviewTaskAnchor Anchor);

    private TaskOrigin? _taskOrigin;
    private RemoteReviewTaskAssignment? _pendingTask;
    private RemoteReviewRecipient[] _taskPeople = [];
    private int _taskAssignee = -1;
    private string _taskTitle = "", _taskDue = "";
    private bool _taskSourceChanged;

    public WorksCommand AssignTask { get; }
    public WorksCommand CancelTask { get; }
    public Visibility TaskEditorVisibility => UiState.Visible(_taskOrigin is not null);
    public bool TaskEditorEnabled => !_busy && _pendingTask is null;
    public string AssignTaskLabel => _pendingTask is null ? "分派任务" : "重试分派";
    public string[] TaskPeople { get; private set; } = [];
    public int TaskAssignee
    {
        get => _taskAssignee;
        set { if (Set(ref _taskAssignee, value)) AssignTask.Requery(); }
    }

    public string TaskTitle
    {
        get => _taskTitle;
        set { if (Set(ref _taskTitle, value)) AssignTask.Requery(); }
    }

    public string TaskDue
    {
        get => _taskDue;
        set { if (Set(ref _taskDue, value)) AssignTask.Requery(); }
    }

    private async Task StartTaskAsync(RemoteReviewPage page, RemoteReviewMessage message, CancellationToken token)
    {
        await LoadTaskPeopleAsync(token);
        if (_disposed) return;
        var target = page.Target!;
        _taskOrigin = new(page.Revision, new(page.Position, target.Id, message.ThreadId, target.Cell, page.Offset));
        string title = string.Join(' ', message.Body.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        int length = Math.Min(title.Length, RemoteReviewTaskAssignment.MaximumTitleLength);
        if (length > 0 && char.IsHighSurrogate(title[length - 1])) length--;
        TaskTitle = title[..length].Trim();
    }

    private async Task LoadTaskPeopleAsync(CancellationToken token)
    {
        var people = await UseSessionAsync((session, ct) => session.ListReviewRecipientsAsync(ct), token);
        if (_disposed) return;
        _taskPeople = people.Self is { } self ? [self, .. people.Recipients] : [.. people.Recipients];
        TaskPeople = [.. _taskPeople.Select(person => person.SubjectId == people.Self?.SubjectId ? $"我 · {person.Name}" : person.Name)];
        Notify(nameof(TaskPeople));
        TaskAssignee = -1;
    }

    private bool CanAssignTask()
    {
        if (_pendingTask is not null) return true;
        return _taskOrigin is not null && !_taskSourceChanged && TaskAssignee >= 0 && TaskAssignee < _taskPeople.Length &&
            !string.IsNullOrWhiteSpace(TaskTitle) && TaskTitle.Length <= RemoteReviewTaskAssignment.MaximumTitleLength &&
            !TaskTitle.Any(char.IsControl) && ReadTaskDue(out _);
    }

    private bool ReadTaskDue(out DateOnly? due)
    {
        due = null;
        if (string.IsNullOrWhiteSpace(TaskDue)) return true;
        if (!DateOnly.TryParseExact(TaskDue.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return false;
        due = date;
        return true;
    }

    private async Task AssignTaskAsync(CancellationToken token)
    {
        if (_pendingTask is null)
        {
            ReadTaskDue(out var due);
            var origin = _taskOrigin!;
            _pendingTask = new(origin.Revision, Guid.NewGuid(), origin.Anchor, _taskPeople[TaskAssignee].SubjectId, TaskTitle.Trim(), due);
        }
        var request = _pendingTask;
        RemoteReviewTask accepted;
        try { accepted = await UseSessionAsync((session, ct) => session.AssignReviewTaskAsync(request, ct), token); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "REVIEW_RECIPIENT_UNAVAILABLE")
        {
            _pendingTask = null;
            await LoadTaskPeopleAsync(token);
            if (!_disposed) Status = "负责人名单已更新，请重新选择。";
            return;
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code is "REVISION_CONFLICT" or "REVIEW_TASK_SOURCE_UPDATED")
        {
            _pendingTask = null;
            _taskSourceChanged = true;
            if (!_disposed) Status = "批注位置已更新。请取消、刷新批注并重新选择任务来源。";
            return;
        }
        catch (WorksSdkException error) when (!error.Diagnostic.Retryable &&
            error.Diagnostic.Code is not ("SERVICE_REQUEST_FAILED" or "INVALID_SERVICE_RESPONSE"))
        {
            _pendingTask = null;
            throw;
        }

        if (_disposed) return;
        ResetTaskDraft();
        await RefreshAfterWriteAsync(accepted.Source.Revision, request.Anchor.Offset, "任务已分派", token);
    }

    private void ResetTaskDraft()
    {
        _taskOrigin = null;
        _pendingTask = null;
        _taskSourceChanged = false;
        TaskTitle = "";
        TaskDue = "";
        TaskAssignee = -1;
        RefreshComposer();
        Requery();
    }
}
