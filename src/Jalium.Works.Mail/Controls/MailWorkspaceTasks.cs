using System.Windows.Input;
using Jalium.UI;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    public static readonly DependencyProperty OpenTaskCommandProperty = DependencyProperty.Register(nameof(OpenTaskCommand), typeof(ICommand),
        typeof(MailWorkspace), new PropertyMetadata(null, static (owner, args) => ((MailWorkspace)owner)._view.NotifyTaskHostChanged()));

    public ICommand? OpenTaskCommand { get => (ICommand?)GetValue(OpenTaskCommandProperty); set => SetValue(OpenTaskCommandProperty, value); }

    public event EventHandler<Guid>? TaskRequested;

    private void ShowTask(Guid id)
    {
        if (OpenTaskCommand is { } command && command.CanExecute(id)) command.Execute(id);
        TaskRequested?.Invoke(this, id);
    }

    private bool HasTaskHost => OpenTaskCommand is not null || TaskRequested is not null;

    private sealed partial class MailView
    {
        private WorkTask? _linkedTask;
        private long _taskLinkGeneration;
        private bool _taskLinkLoading;

        public WorksCommand CreateTaskCommand { get; }
        public WorksCommand ToggleTaskCommand { get; }
        public WorksCommand ShowTaskCommand { get; }
        public Visibility CreateTaskVisibility => UiState.Visible(_selected is not null && _linkedTask is null);
        public Visibility TaskLinkVisibility => UiState.Visible(_linkedTask is not null);
        public Visibility TaskJumpVisibility => UiState.Visible(_owner.HasTaskHost);
        public string TaskAction => _linkedTask?.IsCompleted == true ? "恢复关联待办" : "完成关联待办";
        public string TaskLabel => _linkedTask switch
        {
            { IsCompleted: true } => "关联待办已完成",
            { History.IsEmpty: false, Due: { } due } => $"上次已完成 · 下次 {due.Local:MM-dd HH:mm} {due.Zone}",
            { Due: { } due } => $"关联待办 · 截止 {due.Local:MM-dd HH:mm} {due.Zone}",
            _ => "关联待办 · 待处理"
        };

        internal async Task<bool> RevealMessageAsync(string messageId, CancellationToken token)
        {
            MailConversationItem message;
            try { message = await Session.GetMessageAsync(messageId, token); }
            catch (KeyNotFoundException) { return false; }
            await FlushAsync(token);
            if (!message.Item.IsRead)
            {
                await Session.UpdateMessagesAsync([messageId], isRead: true, cancellationToken: token);
                message = await Session.GetMessageAsync(messageId, token);
            }
            _folder = message.Item.Folder;
            Search = "";
            SetDraft(null);
            SetMessage(message);
            await RefreshAsync(token);
            Report("");
            return true;
        }

        private void RefreshTaskSelection()
        {
            _taskLinkGeneration++;
            _linkedTask = null;
            _taskLinkLoading = false;
            NotifyTaskLink();
            if (_selected is not null) _ = _owner.RunAsync(() => RefreshTaskLinkAsync(Token));
        }

        internal async Task RefreshTaskLinkAsync(CancellationToken token)
        {
            if (_selected is not { } current) return;
            var generation = ++_taskLinkGeneration;
            _taskLinkLoading = true;
            Requery();
            try
            {
                var store = await TasksSdk.OpenAsync(Session.StoragePath, token);
                var task = await store.FindByMailAsync(current.Item.Id, token);
                if (generation == _taskLinkGeneration) _linkedTask = task;
            }
            finally
            {
                if (generation == _taskLinkGeneration && !_owner._disposed)
                { _taskLinkLoading = false; NotifyTaskLink(); }
            }
        }

        internal void NotifyTaskHostChanged() => Notify(nameof(TaskJumpVisibility));

        private async Task CreateTaskAsync()
        {
            if (_selected is not { } current) return;
            var store = await TasksSdk.OpenAsync(Session.StoragePath, Token);
            await store.EnsureMailTaskAsync(current, Token);
            await RefreshTaskLinkAsync(Token);
            Report("已关联邮件和待办。");
        }

        private async Task ToggleTaskAsync()
        {
            if (_linkedTask is not { } task) return;
            var store = await TasksSdk.OpenAsync(Session.StoragePath, Token);
            try
            {
                var result = await store.SetCompletedAsync(task.Key, task.Revision, !task.IsCompleted, Token);
                Report(task.IsCompleted ? "已恢复关联待办。" : result.IsCompleted ? "已完成关联待办。" : "本次已完成，已生成下一次待办。");
            }
            finally { await RefreshTaskLinkAsync(Token); }
        }

        private void NotifyTaskLink()
        {
            Changed(nameof(CreateTaskVisibility), nameof(TaskLinkVisibility), nameof(TaskJumpVisibility), nameof(TaskAction), nameof(TaskLabel));
            Requery();
        }
    }
}
