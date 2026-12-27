using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Threading;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private sealed partial class MailView : Bindable
    {
        private static readonly (MailFolder? Folder, string Label, string Icon)[] Destinations =
        [
            (MailFolder.Inbox, "收件箱", "\uE715"), (null, "草稿", "\uE70F"), (MailFolder.Archive, "归档", "\uE7B8"),
            (MailFolder.Junk, "垃圾邮件", "\uE7BA"), (MailFolder.Trash, "回收站", "\uE74D")
        ];
        private readonly MailWorkspace _owner;
        private readonly DispatcherTimer _autosave;
        private readonly SemaphoreSlim _saving = new(1, 1);
        private MailWorkspaceSession? _session;
        private MailFolder? _folder = MailFolder.Inbox;
        private MailConversationItem? _selected;
        private MailDraft? _saved, _draft;
        private string _search = "", _status = "正在打开本地邮箱…";
        private bool _busy;

        internal MailView(MailWorkspace owner)
        {
            _owner = owner;
            Rules = new RuleTools(owner);
            Migration = new MigrationTools(owner, LeaveMigrationAsync);
            Protection = new ProtectionTools(owner, QueueProtectedAsync);
            Protection.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(Protection.IsOpen)) return;
                Notify(nameof(MailPageVisibility));
                Requery();
            };
            OpenSmime = Action(OpenSmimeAsync, () => Wrapper != MailSmimeKind.None && _owner._smimeSurface is not null);
            ProtectDraft = Action(ProtectDraftAsync, () => _draft is not null && ActiveAccount is not null && _owner._smimeSurface is not null);
            Rules.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Rules.MailVisibility)) Notify(nameof(MailPageVisibility)); };
            Migration.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Migration.IsOpen)) Notify(nameof(MailPageVisibility)); };
            OpenMigration = Action(() => PreviewMigrationAsync(null));
            OpenDelegation = Action(OpenDelegationAsync);
            NavigateMailbox = Action(SwitchMailboxPage);
            ToggleReaderActions = Action(ToggleActions);
            ToggleMailboxTools = Action(ToggleMailboxBar);
            OpenRulesCommand = Action(OpenRulesAsync);
            _autosave = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(650) };
            _autosave.Tick += SaveTick;
            _deliveryTimer = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromSeconds(4) };
            _deliveryTimer.Tick += DeliveryTick;
            NewDraftCommand = Action(NewDraftAsync);
            ImportCommand = Action(owner.PickImportAsync);
            SearchCommand = Action(SearchAsync);
            ClearSearchCommand = Action(async () => { Search = ""; await SearchAsync(); });
            ArchiveCommand = Action(() => MoveAsync(MailFolder.Archive), () => _selected?.Item.Folder != MailFolder.Archive && _selected is not null);
            JunkCommand = Action(() => MoveAsync(MailFolder.Junk), () => _selected?.Item.Folder != MailFolder.Junk && _selected is not null);
            TrashCommand = Action(() => MoveAsync(MailFolder.Trash), () => _selected?.Item.Folder != MailFolder.Trash && _selected is not null);
            InboxCommand = Action(() => MoveAsync(MailFolder.Inbox), () => _selected?.Item.Folder != MailFolder.Inbox && _selected is not null);
            ReadCommand = Action(ToggleReadAsync, () => _selected is not null);
            FlagCommand = Action(ToggleFlagAsync, () => _selected is not null);
            ExportCommand = Action(ExportAsync, () => _selected is not null);
            SaveDraftCommand = Action(() => FlushAsync(owner._lifetime.Token), () => _draft is not null && _draft != _saved);
            ExportDraftCommand = Action(ExportDraftAsync, () => _draft is not null);
            CloseDraftCommand = Action(CloseDraftAsync, () => _draft is not null);
            ToggleRecipientsCommand = Action(ToggleRecipientsAsync, () => _draft is not null);
            RememberSenderCommand = Action(RememberSenderAsync, () => _selected?.Message.From.Length > 0);
            RecipientToCommand = new(() => SelectRecipientField(RecipientField.To));
            RecipientCcCommand = new(() => SelectRecipientField(RecipientField.Cc));
            RecipientBccCommand = new(() => SelectRecipientField(RecipientField.Bcc));
            CreateTaskCommand = Action(CreateTaskAsync, () => _selected is not null && !_taskLinkLoading && _linkedTask is null);
            ToggleTaskCommand = Action(ToggleTaskAsync, () => !_taskLinkLoading && _linkedTask is not null);
            ShowTaskCommand = new(() => { if (_linkedTask is { } task) _owner.ShowTask(task.Id); }, () => _linkedTask is not null);
            AddAccountCommand = Action(AddAccountAsync);
            RemoveAccountCommand = Action(RemoveAccountAsync, () => ActiveAccount is not null);
            CredentialCommand = Action(UpdateCredentialAsync, () => ActiveAccount is not null);
            RefreshInboxCommand = Action(ReceiveAsync, () => ActiveAccount is not null);
            SubmitDueCommand = Action(StartDeliveryAsync, () => ActiveAccount is not null && !_dispatching);
            OpenOutboxCommand = Action(OpenOutboxAsync);
            AttachFilesCommand = Action(PickFilesAsync, () => _draft is not null);
            ClearFilesCommand = Action(() => { SetAttachmentPaths([]); return Task.CompletedTask; }, () => !_attachmentPaths.IsEmpty);
            QueueDraftCommand = Action(QueueCurrentDraftAsync, () => _draft is not null && ActiveAccount is not null);
        }

        public ObservableCollection<FolderRow> Folders { get; } = [];
        public ObservableCollection<MessageRow> Rows { get; } = [];
        public ObservableCollection<AttachmentRow> Attachments { get; } = [];
        public WorksCommand NewDraftCommand { get; }
        public WorksCommand ImportCommand { get; }
        public WorksCommand SearchCommand { get; }
        public WorksCommand ClearSearchCommand { get; }
        public WorksCommand ArchiveCommand { get; }
        public WorksCommand JunkCommand { get; }
        public WorksCommand TrashCommand { get; }
        public WorksCommand InboxCommand { get; }
        public WorksCommand ReadCommand { get; }
        public WorksCommand FlagCommand { get; }
        public WorksCommand ExportCommand { get; }
        public WorksCommand SaveDraftCommand { get; }
        public WorksCommand ExportDraftCommand { get; }
        public WorksCommand CloseDraftCommand { get; }
        public string Heading => Destinations.First(destination => destination.Folder == _folder).Label;
        public string Search { get => _search; set => Set(ref _search, value); }
        public string Status => _status;
        public string EmptyTitle => _search.Length > 0 ? "没有找到邮件" : _folder is null ? "还没有草稿" : "此文件夹暂无邮件";
        public string EmptyDescription => _search.Length > 0 ? "试试其他发件人、主题或附件名称。" :
            _folder is null ? "用上方的“新建邮件”开始写作。" : "导入 EML 或将邮件移动到这里。";
        public string Subject => _selected?.Message.Subject is { Length: > 0 } subject ? subject : "无主题";
        public string Sender => FormatAddresses(_selected?.Message.From) is { Length: > 0 } sender ? sender : "未知发件人";
        public string Recipients => FormatAddresses(_selected?.Message.To);
        public string CcLine => FormatAddresses(_selected?.Message.Cc);
        public string Avatar => RowAvatar(_selected?.Message);
        public string Date => _selected?.Message.Date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
        public string Body => _selected?.Message.Body is { Length: > 0 } body ? body : "此邮件没有可显示的正文。";
        public string BodyNote => _selected?.Message.Notices is { IsEmpty: false } notices ? string.Join(" ", notices) :
            _selected?.Message.FromHtml == true ? "安全文本预览 · 原始 HTML 可通过 EML 导出" : "";
        public string ReadLabel => _selected?.Item.IsRead == true ? "标为未读" : "标为已读";
        public string FlagLabel => _selected?.Item.IsFlagged == true ? "取消旗标" : "加旗标";
        public bool IsFlagged => _selected?.Item.IsFlagged == true;
        public Visibility ReaderVisibility => UiState.Visible(_selected is not null && _draft is null);
        public Visibility DraftVisibility => UiState.Visible(_draft is not null);
        public Visibility WelcomeVisibility => UiState.Visible(_draft is null && _selected is null);
        public Visibility EmptyVisibility => UiState.Visible(Rows.Count == 0);
        public Visibility NoteVisibility => UiState.Visible(Wrapper == MailSmimeKind.None && BodyNote.Length > 0);
        public Visibility AttachmentVisibility => UiState.Visible(Attachments.Count > 0);
        public Visibility CcVisibility => UiState.Visible(CcLine.Length > 0);
        public Visibility RestoreVisibility => UiState.Visible(_selected is not null && _selected.Item.Folder != MailFolder.Inbox);
        public string DraftStatus => _draft != _saved ? "等待自动保存" : _saved is { } draft ? $"已保存到本机 · {draft.ModifiedAt.LocalDateTime:HH:mm:ss}" : "";
        public string DraftFrom { get => _draft?.From ?? ""; set => Edit(draft => draft with { From = value }); }
        public string DraftTo { get => _draft?.To ?? ""; set => Edit(draft => draft with { To = value }); }
        public string DraftCc { get => _draft?.Cc ?? ""; set => Edit(draft => draft with { Cc = value }); }
        public string DraftBcc { get => _draft?.Bcc ?? ""; set => Edit(draft => draft with { Bcc = value }); }
        public string DraftSubject { get => _draft?.Subject ?? ""; set => Edit(draft => draft with { Subject = value }); }
        public string DraftBody { get => _draft?.Body ?? ""; set => Edit(draft => draft with { Body = value }); }

        private CancellationToken Token => _owner._lifetime.Token;
        private MailWorkspaceSession Session => _session ?? throw new InvalidOperationException("本地邮箱尚未打开。");

        internal async Task InitializeAsync(MailWorkspaceSession session, CancellationToken token)
        {
            _session = session;
            await RefreshDeliveryAsync(token);
            await RefreshAsync(token);
            Report("");
        }

        internal async Task ImportAsync(string path, CancellationToken token)
        {
            await FlushAsync(token);
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, useAsync: true);
            var imported = await Session.ImportEmlAsync(source, cancellationToken: token);
            SetDraft(null);
            Search = "";
            _folder = imported.Item.Folder;
            SetMessage(imported);
            await RefreshAsync(token);
            Report("邮件已导入本机。");
        }

        internal async Task FlushAsync(CancellationToken token)
        {
            StopTimer();
            await _saving.WaitAsync(token);
            try
            {
                while (_draft is { } edited && _saved is { } original && edited != original)
                {
                    var saved = await Session.SaveDraftAsync(edited, original.Revision, token);
                    _saved = saved;
                    _draft = _draft == edited ? saved : _draft! with { Revision = saved.Revision, ModifiedAt = saved.ModifiedAt };
                    Notify(nameof(DraftStatus));
                }
                Requery();
            }
            finally { _saving.Release(); }
        }

        internal void StopTimer() => _autosave.Stop();
        internal void Report(string status) { _status = status; Notify(nameof(Status)); }

        private async void SaveTick(object? sender, EventArgs e)
        {
            StopTimer();
            await _owner.RunAsync(() => FlushAsync(Token));
        }

        private void Edit(Func<MailDraft, MailDraft> edit, [CallerMemberName] string? name = null)
        {
            if (_draft is not { } current) return;
            var changed = edit(current);
            if (changed == current) return;
            _draft = changed;
            Notify(name);
            Notify(nameof(DraftStatus));
            StopTimer();
            _autosave.Start();
            Requery();
        }

        private async Task RefreshAsync(CancellationToken token)
        {
            var snapshot = await Session.SnapshotAsync(token);
            Folders.Clear();
            foreach (var (folder, label, icon) in Destinations)
            {
                int count = folder is null ? snapshot.Drafts.Length : snapshot.Messages.Count(item => item.Folder == folder &&
                    (folder != MailFolder.Inbox || !item.IsRead));
                Folders.Add(new(label, icon, count > 0 ? count.ToString() : "", !_outboxOpen && folder == _folder, Action(() => ChooseFolderAsync(folder))));
            }
            Rows.Clear();
            if (_outboxOpen)
            {
                Requery();
                return;
            }
            if (_folder is null)
            {
                foreach (var draft in snapshot.Drafts.Where(draft => Search.Length == 0 || draft.Subject.Contains(Search, StringComparison.OrdinalIgnoreCase) ||
                    draft.Body.Contains(Search, StringComparison.OrdinalIgnoreCase) || draft.To.Contains(Search, StringComparison.OrdinalIgnoreCase)))
                    Rows.Add(new("草稿", HeadingOrDefault(draft.Subject), Snippet(draft.Body), DraftDate(draft.ModifiedAt), false, _draft?.Id == draft.Id,
                        Action(() => SelectDraftAsync(draft)), "\uE70F"));
            }
            else
            {
                var messages = await Session.SearchAsync(new(Search, Folder: _folder), token);
                foreach (var item in messages)
                    Rows.Add(new(FormatAddresses(item.Message.From, compact: true) is { Length: > 0 } from ? from : "未知发件人",
                        HeadingOrDefault(item.Message.Subject), item.Message.Smime == MailSmimeKind.None ? Snippet(item.Message.Body) : "S/MIME · 受保护的邮件", DraftDate(item.Message.Date ?? item.Item.ImportedAt),
                        !item.Item.IsRead, _selected?.Item.Id == item.Item.Id, Action(() => SelectMessageAsync(item.Item.Id)), item.Item.IsFlagged ? "\uE7C1" : "\uE715"));
            }
            Changed(nameof(Heading), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyDescription));
            Requery();
        }

        private async Task ChooseFolderAsync(MailFolder? folder)
        {
            await FlushAsync(Token);
            SetOutboxOpen(false);
            _folder = folder;
            Search = "";
            SetDraft(null);
            SetMessage(null);
            await RefreshAsync(Token);
            Report("");
        }

        private async Task SearchAsync()
        {
            await RefreshAsync(Token);
            Report(Search.Length == 0 ? "" : $"本地搜索 · {Rows.Count} 项结果");
        }

        private async Task SelectMessageAsync(string id)
        {
            await FlushAsync(Token);
            await Session.UpdateMessagesAsync([id], isRead: true, cancellationToken: Token);
            SetDraft(null);
            SetMessage(await Session.GetMessageAsync(id, Token));
            await RefreshAsync(Token);
            Report("");
        }

        private async Task MoveAsync(MailFolder target)
        {
            if (_selected is not { } current) return;
            await Session.UpdateMessagesAsync([current.Item.Id], folder: target, cancellationToken: Token);
            SetMessage(null);
            await RefreshAsync(Token);
            Report($"已移到{Destinations.First(destination => destination.Folder == target).Label}。");
        }

        private async Task ToggleReadAsync()
        {
            if (_selected is not { } current) return;
            await Session.UpdateMessagesAsync([current.Item.Id], isRead: !current.Item.IsRead, cancellationToken: Token);
            SetMessage(await Session.GetMessageAsync(current.Item.Id, Token));
            await RefreshAsync(Token);
        }

        private async Task ToggleFlagAsync()
        {
            if (_selected is not { } current) return;
            await Session.UpdateMessagesAsync([current.Item.Id], isFlagged: !current.Item.IsFlagged, cancellationToken: Token);
            SetMessage(await Session.GetMessageAsync(current.Item.Id, Token));
            await RefreshAsync(Token);
        }

        private async Task NewDraftAsync()
        {
            await FlushAsync(Token);
            var draft = await Session.CreateDraftAsync(Token);
            Search = "";
            _folder = null;
            SetMessage(null);
            SetDraft(draft);
            await RefreshAsync(Token);
            Report("");
        }

        private async Task SelectDraftAsync(MailDraft draft)
        {
            await FlushAsync(Token);
            var snapshot = await Session.SnapshotAsync(Token);
            SetMessage(null);
            SetDraft(snapshot.Drafts.FirstOrDefault(item => item.Id == draft.Id));
            await RefreshAsync(Token);
        }

        private async Task CloseDraftAsync()
        {
            await FlushAsync(Token);
            SetDraft(null);
            await RefreshAsync(Token);
        }

        private async Task ExportAsync()
        {
            if (_selected is not { } current) return;
            if (await _owner.SaveFileAsync("导出 EML", "邮件.eml", "EML 邮件|*.eml",
                    output => Session.ExportEmlAsync(current.Item.Id, output, Token))) Report("已导出本地 EML。");
        }

        private async Task ExportDraftAsync()
        {
            await FlushAsync(Token);
            if (_draft is not { } draft) return;
            if (await _owner.SaveFileAsync("导出草稿", "草稿.eml", "EML 邮件|*.eml",
                    output => Session.ExportDraftAsync(draft.Id, output, Token))) Report("已导出本地草稿。");
        }

        private async Task SaveAttachmentAsync(string id, MailAttachment part)
        {
            if (await _owner.SaveFileAsync("保存邮件附件", part.Name, "所有文件|*.*",
                    output => Session.ExportAttachmentAsync(id, part.Index, output, Token))) Report($"已保存 {part.Name}。");
        }

        private void SetMessage(MailConversationItem? message)
        {
            if (message is not null) SetOutboxOpen(false);
            var previousId = _selected?.Item.Id;
            _selected = message;
            RevealMailbox();
            if (previousId != message?.Item.Id) RefreshTaskSelection();
            Attachments.Clear();
            if (message is not null)
                foreach (var part in message.Message.Attachments)
                    Attachments.Add(new(part.Name, part.IsInline ? "内嵌资源" : part.MediaType,
                        Action(() => SaveAttachmentAsync(message.Item.Id, part))));
            Changed(nameof(Subject), nameof(Sender), nameof(Recipients), nameof(CcLine), nameof(Avatar), nameof(Date), nameof(Body),
                nameof(ProtectedVisibility), nameof(ProtectedLabel), nameof(ProtectionAction), nameof(NormalBodyVisibility),
                nameof(BodyNote), nameof(ReadLabel), nameof(FlagLabel), nameof(IsFlagged), nameof(NoteVisibility), nameof(AttachmentVisibility),
                nameof(CcVisibility), nameof(RestoreVisibility), nameof(ReaderVisibility), nameof(WelcomeVisibility));
            Requery();
        }

        private void SetDraft(MailDraft? draft)
        {
            StopTimer();
            if (draft is not null) SetOutboxOpen(false);
            if (_draft?.Id != draft?.Id)
            {
                SetAttachmentPaths([]);
                DelayMinutes = "0";
            }
            _draft = _saved = draft;
            RevealMailbox();
            HideRecipients();
            Changed(nameof(DraftFrom), nameof(DraftTo), nameof(DraftCc), nameof(DraftBcc), nameof(DraftSubject), nameof(DraftBody), nameof(DraftStatus),
                nameof(DraftVisibility), nameof(ReaderVisibility), nameof(WelcomeVisibility));
            Requery();
        }

        private WorksCommand Action(Func<Task> action, Func<bool>? enabled = null) =>
            new(() => _ = ExecuteAsync(action), () => _session is not null && !_busy && !Protection.IsOpen && (enabled?.Invoke() ?? true));

        private async Task ExecuteAsync(Func<Task> action)
        {
            if (_busy) return;
            _busy = true;
            Requery();
            try { await _owner.RunAsync(action); }
            finally { _busy = false; Requery(); }
        }

        private void Requery()
        {
            foreach (var command in new[] { OpenSmime, OpenDelegation, OpenMigration, NavigateMailbox, ToggleMailboxTools, ToggleReaderActions, OpenRulesCommand, NewDraftCommand, ImportCommand, SearchCommand, ClearSearchCommand, ArchiveCommand, JunkCommand,
                TrashCommand, InboxCommand, ReadCommand, FlagCommand, ExportCommand, SaveDraftCommand, ExportDraftCommand, CloseDraftCommand,
                ToggleRecipientsCommand, RememberSenderCommand, CreateTaskCommand, ToggleTaskCommand, ShowTaskCommand }) command.Requery();
            foreach (var row in Folders) row.Open.Requery();
            foreach (var row in Rows) row.Open.Requery();
            foreach (var row in Attachments) row.Save.Requery();
            RequeryDelivery();
        }

        private void Changed(params string[] properties) { foreach (var property in properties) Notify(property); }
        private static string HeadingOrDefault(string subject) => string.IsNullOrWhiteSpace(subject) ? "无主题" : subject;
        private static string DraftDate(DateTimeOffset date) => date.LocalDateTime.ToString("MM-dd");
        private static string Snippet(string body) => MailMime.SafeText(body, 160, singleLine: true).Trim();
        private static string RowAvatar(MailMessage? value)
        {
            string name = FormatAddresses(value?.From, compact: true);
            return name.Length == 0 ? "信" : System.Globalization.StringInfo.GetNextTextElement(name).ToUpperInvariant();
        }
        private static string FormatAddresses(ImmutableArray<MailAddress>? list, bool compact = false) => list is not { } addresses ? "" :
            string.Join("，", addresses.Select(address => address.Name.Length == 0 ? address.Address : compact ? address.Name : $"{address.Name} <{address.Address}>"));
    }

    private sealed record FolderRow(string Label, string Icon, string Count, bool IsCurrent, WorksCommand Open);
    private sealed record MessageRow(string Sender, string Subject, string Snippet, string Date, bool IsUnread, bool IsCurrent, WorksCommand Open, string Icon)
    {
        public Visibility UnreadVisibility => UiState.Visible(IsUnread);
    }
    private sealed record AttachmentRow(string Name, string Detail, WorksCommand Save);
}
