using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Threading;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private Task<ContentDialogResult> ShowMailDialogAsync(ContentDialog dialog)
    {
        if (Window.GetWindow(this) is not { } window) return Task.FromResult(ContentDialogResult.None);
        if (!window.IsActive) window.Activate();
        if (Application.Current is not { } app || ReferenceEquals(app.MainWindow, window)) return dialog.ShowAsync();
        var previous = app.MainWindow;
        app.MainWindow = window;
        try { return dialog.ShowAsync(); }
        finally { app.MainWindow = previous; }
    }

    private async Task<MailAccount?> RequestAccountAsync()
    {
        var content = new MailAccountPrompt();
        var dialog = new ContentDialog
        {
            Title = "添加邮箱账户", Content = content, PrimaryButtonText = "添加账户",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        MailAccount? account = null;
        dialog.Opened += (_, _) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (dialog.IsVisible) content.FocusAddress();
        });
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = !content.TryReadAccount(out account);
        return await ShowMailDialogAsync(dialog) == ContentDialogResult.Primary ? account : null;
    }

    private async Task<string?> RequestCredentialAsync(MailAccount account)
    {
        string type = account.Authentication == MailAuthentication.OAuth2 ? "OAuth2 访问令牌" : "密码或应用专用密码";
        var content = new MailCredentialPrompt { Message = $"{account.Address}\n输入{type}，凭证仅用于本次应用运行。" };
        var dialog = new ContentDialog
        {
            Title = "邮箱登录凭证", Content = content, PrimaryButtonText = "继续",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        string? credential = null;
        dialog.Opened += (_, _) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (dialog.IsVisible) content.FocusCredential();
        });
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = !content.TryReadCredential(out credential);
        try { return await ShowMailDialogAsync(dialog) == ContentDialogResult.Primary ? credential : null; }
        finally { content.Clear(); }
    }

    private async Task<bool> ConfirmDeliveryActionAsync(string title, string detail, string button) =>
        await ShowMailDialogAsync(new ContentDialog
        {
            Title = title, Content = detail, PrimaryButtonText = button, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        }) == ContentDialogResult.Primary;

    private sealed partial class MailView
    {
        private readonly DispatcherTimer _deliveryTimer;
        private readonly Dictionary<Guid, string> _credentials = [];
        private MailDeliverySnapshot _delivery = new(-1, [], []);
        private ImmutableArray<string> _attachmentPaths = [];
        private Guid? _activeAccount;
        private string _delayMinutes = "0";
        private bool _outboxOpen, _dispatching;

        public ObservableCollection<AccountRow> AccountRows { get; } = [];
        public ObservableCollection<OutboxRow> OutboxRows { get; } = [];
        public WorksCommand AddAccountCommand { get; }
        public WorksCommand RemoveAccountCommand { get; }
        public WorksCommand CredentialCommand { get; }
        public WorksCommand RefreshInboxCommand { get; }
        public WorksCommand SubmitDueCommand { get; }
        public WorksCommand OpenOutboxCommand { get; }
        public WorksCommand AttachFilesCommand { get; }
        public WorksCommand ClearFilesCommand { get; }
        public WorksCommand QueueDraftCommand { get; }
        public bool OutboxCurrent => _outboxOpen;
        public Visibility OutboxVisibility => UiState.Visible(_outboxOpen && !NavOpen);
        public Visibility MessageWorkspaceVisibility => UiState.Visible(!_outboxOpen);
        public Visibility EmptyOutboxVisibility => UiState.Visible(OutboxRows.Count == 0);
        public Visibility AccountOptionsVisibility => UiState.Visible(ActiveAccount is not null);
        public Visibility ClearFilesVisibility => UiState.Visible(!_attachmentPaths.IsEmpty);
        public string DelayMinutes { get => _delayMinutes; set => Set(ref _delayMinutes, value); }
        public string AttachmentSummary => string.Join("、", _attachmentPaths.Select(Path.GetFileName));
        public string OutboxCount
        {
            get
            {
                int count = _delivery.Outbox.Count(item => item.Status is MailOutboxStatus.Queued or MailOutboxStatus.RetryScheduled or
                    MailOutboxStatus.Sending or MailOutboxStatus.DeliveryUnknown);
                return count > 0 ? count.ToString() : "";
            }
        }
        public string SendingAccount => ActiveAccount is { } account ? $"使用 {account.Address} 发送" : "添加邮箱账户后可发送邮件";
        private MailAccount? ActiveAccount => _delivery.Accounts.FirstOrDefault(item => item.Id == _activeAccount);

        internal void ForgetCredentials()
        {
            _deliveryTimer.Stop();
            _credentials.Clear();
        }

        private void RequeryDelivery()
        {
            foreach (var command in new[] { AddAccountCommand, RemoveAccountCommand, CredentialCommand, RefreshInboxCommand, SubmitDueCommand,
                OpenOutboxCommand, AttachFilesCommand, ClearFilesCommand, QueueDraftCommand, ProtectDraft }) command.Requery();
            foreach (var row in AccountRows) row.Select.Requery();
            foreach (var row in OutboxRows)
            {
                row.Retry.Requery();
                row.Cancel.Requery();
                row.Check.Requery();
                row.Stop.Requery();
                row.Clear.Requery();
            }
        }

        private async Task RefreshDeliveryAsync(CancellationToken token)
        {
            var snapshot = await Session.GetDeliverySnapshotAsync(token);
            if (_owner._disposed || snapshot.Revision < _delivery.Revision) return;
            var previous = _delivery;
            _delivery = snapshot;
            if (ActiveAccount is null) _activeAccount = _delivery.Accounts.FirstOrDefault()?.Id;
            if (AccountRows.Count == 0 || !previous.Accounts.SequenceEqual(_delivery.Accounts)) RefreshAccountRows();
            if (!previous.Outbox.SequenceEqual(_delivery.Outbox) || !previous.Accounts.SequenceEqual(_delivery.Accounts))
            {
                OutboxRows.Clear();
                foreach (var item in _delivery.Outbox)
                {
                    var account = _delivery.Accounts.FirstOrDefault(value => value.Id == item.AccountId);
                    OutboxRows.Add(new(item, account?.Address ?? "已移除的账户",
                        Action(() => UpdateOutboxAsync(() => Session.RetryOutboxAsync(item.Id, Token))),
                        Action(() => UpdateOutboxAsync(() => Session.CancelOutboxAsync(item.Id, Token))),
                        Action(() => CheckSubmissionAsync(item)),
                        Action(() => StopCheckingAsync(item)),
                        Action(async () => { await Session.RemoveOutboxItemAsync(item.Id, Token); await RefreshDeliveryAsync(Token); })));
                }
                Changed(nameof(OutboxCount), nameof(EmptyOutboxVisibility));
            }
            RequeryDelivery();
        }

        private void RefreshAccountRows()
        {
            AccountRows.Clear();
            foreach (var account in _delivery.Accounts)
                AccountRows.Add(new(account.DisplayName, account.Address, account.Id == _activeAccount, Action(() =>
                {
                    _activeAccount = account.Id;
                    RefreshAccountRows();
                    RequeryDelivery();
                    return Task.CompletedTask;
                })));
            Changed(nameof(AccountOptionsVisibility), nameof(SendingAccount));
        }

        private void SetOutboxOpen(bool open)
        {
            if (_outboxOpen == open) return;
            _outboxOpen = open;
            RevealMailbox();
            Changed(nameof(OutboxCurrent), nameof(OutboxVisibility), nameof(MessageWorkspaceVisibility));
        }

        private async Task OpenOutboxAsync()
        {
            await FlushAsync(Token);
            SetDraft(null);
            SetMessage(null);
            SetOutboxOpen(true);
            await RefreshDeliveryAsync(Token);
            await RefreshAsync(Token);
            Report("");
        }

        private async Task AddAccountAsync()
        {
            if (await _owner.RequestAccountAsync() is not { } account) return;
            await Session.AddAccountAsync(account, Token);
            _activeAccount = account.Id;
            await RefreshDeliveryAsync(Token);
            Report($"已添加 {account.Address}。");
        }

        private async Task RemoveAccountAsync()
        {
            if (ActiveAccount is not { } account ||
                !await _owner.ConfirmDeliveryActionAsync("移除邮箱账户", $"移除 {account.Address} 的连接设置和该账户的本地规则，保留缓存邮件。已发布的服务器规则仍会执行，如需停用请先在收件规则中发布停用。", "移除账户")) return;
            await Session.RemoveAccountAsync(account.Id, Token);
            _credentials.Remove(account.Id);
            if (_credentials.Count == 0) _deliveryTimer.Stop();
            await RefreshDeliveryAsync(Token);
            Report("已移除邮箱账户。");
        }

        private async Task<string?> CredentialAsync(MailAccount account, bool replace = false)
        {
            if (!replace && _credentials.TryGetValue(account.Id, out var saved)) return saved;
            if (await _owner.RequestCredentialAsync(account) is not { } credential) return null;
            Token.ThrowIfCancellationRequested();
            _credentials[account.Id] = credential;
            _deliveryTimer.Start();
            return credential;
        }

        private async Task UpdateCredentialAsync()
        {
            if (ActiveAccount is { } account && await CredentialAsync(account, replace: true) is not null)
                Report("已更新本次运行的邮箱凭证。");
        }

        private async Task ReceiveAsync()
        {
            if (ActiveAccount is not { } account || await CredentialAsync(account) is not { } credential) return;
            Report($"正在收取 {account.Address} 的邮件…");
            var result = await Session.RefreshInboxAsync(account.Id, credential, Token);
            if (_selected is { } current) SetMessage(await Session.GetMessageAsync(current.Item.Id, Token));
            await RefreshAsync(Token);
            string description = $"收取 {result.Downloaded} 封，服务器已移除 {result.RemovedOnServer} 封";
            if (result.Skipped > 0) description += $"，跳过 {result.Skipped} 封超限或无法读取的邮件";
            Report(result.HasMore ? $"{description}。可再次收取下一页。" : description + "。");
        }

        private Task PickFilesAsync()
        {
            if (Window.GetWindow(_owner) is not { } window) return Task.CompletedTask;
            var picker = new Microsoft.Win32.OpenFileDialog { Title = "添加邮件附件", Filter = "所有文件|*.*", Multiselect = true };
            if (picker.ShowDialog(window) != true) return Task.CompletedTask;
            var paths = _attachmentPaths.Concat(picker.FileNames)
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToImmutableArray();
            if (paths.Length > 20 || paths.Sum(path => new FileInfo(path).Length) > 20 * 1024 * 1024)
                throw new InvalidDataException("每封邮件最多添加 20 个附件，合计不超过 20 MB。");
            SetAttachmentPaths(paths);
            return Task.CompletedTask;
        }

        private void SetAttachmentPaths(ImmutableArray<string> paths)
        {
            _attachmentPaths = paths;
            Changed(nameof(AttachmentSummary), nameof(ClearFilesVisibility));
        }

        private async Task QueueCurrentDraftAsync() => await QueueAsync(await PrepareQueueAsync(), null, Token);

        private async Task QueueAsync(QueueRequest request, MailSmimeProtection? protection, CancellationToken token)
        {
            var (account, draft, delay, paths) = request;
            var attachments = ImmutableArray.CreateBuilder<MailAttachmentSource>();
            try
            {
                foreach (string path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    attachments.Add(new(Path.GetFileName(path), new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true)));
                }
                var due = DateTimeOffset.UtcNow.AddMinutes(delay);
                var item = protection is null
                    ? await Session.QueueDraftAsync(account.Id, draft.Id, draft.Revision, due, attachments.ToImmutable(), token)
                    : await Session.QueueProtectedDraftAsync(account.Id, draft.Id, draft.Revision, protection, due, attachments.ToImmutable(), token);
                await RefreshDeliveryAsync(Token);
                Report($"发件箱 · {HeadingOrDefault(item.Subject)} · {OutboxRow.Label(item.Status)}");
            }
            finally
            {
                foreach (var attachment in attachments) await attachment.Content.DisposeAsync();
            }
        }

        private async Task StartDeliveryAsync()
        {
            if (ActiveAccount is not { } account || await CredentialAsync(account) is not { } credential) return;
            _ = _owner.RunAsync(() => DispatchAsync(account.Id, credential, interactive: true));
        }

        private void DeliveryTick(object? sender, EventArgs e)
        {
            if (_busy || _dispatching || _owner._disposed) return;
            var now = DateTimeOffset.UtcNow;
            foreach (var item in _delivery.Outbox)
            {
                if (item.DueAt > now || item.Status is not (MailOutboxStatus.Queued or MailOutboxStatus.RetryScheduled) ||
                    !_credentials.TryGetValue(item.AccountId, out string? credential)) continue;
                _ = _owner.RunAsync(() => DispatchAsync(item.AccountId, credential, interactive: false));
                return;
            }
        }

        private async Task DispatchAsync(Guid account, string credential, bool interactive)
        {
            if (_dispatching) return;
            _dispatching = true;
            RequeryDelivery();
            Report("正在处理发件箱…");
            try
            {
                var item = await Session.SubmitNextAsync(account, credential, Token);
                await RefreshDeliveryAsync(Token);
                if (item is not null)
                    Report($"发件箱 · {HeadingOrDefault(item.Subject)} · {OutboxRow.Label(item.Status)}");
                else if (interactive) Report("所选账户当前没有可提交的邮件，或发件箱正在处理另一封邮件。");
                else Report("");
            }
            finally { _dispatching = false; RequeryDelivery(); }
        }

        private async Task CheckSubmissionAsync(MailOutboxItem item)
        {
            var account = _delivery.Accounts.FirstOrDefault(value => value.Id == item.AccountId);
            if (account is null || await CredentialAsync(account) is not { } credential) return;
            await UpdateOutboxAsync(() => Session.CheckSubmissionAsync(item.Id, credential, Token));
        }

        private async Task StopCheckingAsync(MailOutboxItem item)
        {
            if (await _owner.ConfirmDeliveryActionAsync("结束核查", "这封邮件可能已投递。结束核查后会保留当前草稿修订的投递记录。", "结束核查"))
                await UpdateOutboxAsync(() => Session.StopCheckingSubmissionAsync(item.Id, Token));
        }

        private async Task UpdateOutboxAsync(Func<Task<MailOutboxItem>> operation)
        {
            var item = await operation();
            await RefreshDeliveryAsync(Token);
            Report($"发件箱 · {HeadingOrDefault(item.Subject)} · {OutboxRow.Label(item.Status)}");
        }
    }

    private sealed record AccountRow(string Name, string Address, bool IsCurrent, WorksCommand Select)
    {
        public Visibility AddressVisibility => UiState.Visible(!string.Equals(Name, Address, StringComparison.OrdinalIgnoreCase));
    }
    private sealed record OutboxRow(MailOutboxItem Item, string Address, WorksCommand Retry, WorksCommand Cancel,
        WorksCommand Check, WorksCommand Stop, WorksCommand Clear)
    {
        public string Subject => string.IsNullOrWhiteSpace(Item.Subject) ? "无主题" : Item.Subject;
        public string State => Label(Item.Status);
        public bool NeedsReview => Item.Status is MailOutboxStatus.Rejected or MailOutboxStatus.DeliveryUnknown or MailOutboxStatus.Unconfirmed;
        public string Time => Item.Status switch
        {
            MailOutboxStatus.Queued or MailOutboxStatus.RetryScheduled => $"计划发送 {Item.DueAt.LocalDateTime:MM-dd HH:mm}",
            MailOutboxStatus.Sent => $"服务器接收 {Item.AcceptedAt?.LocalDateTime:MM-dd HH:mm}",
            _ => $"加入于 {Item.QueuedAt.LocalDateTime:MM-dd HH:mm}"
        };
        public string Detail => (Item.Protection switch
        {
            MailProtection.Signed => "S/MIME · 已签名",
            MailProtection.SignedAndEncrypted => "S/MIME · 已签名并加密",
            _ => ""
        }) + (Item.StatusDetail is { Length: > 0 } detail ? (Item.Protection == MailProtection.None ? "" : "　") + detail : "");
        public Visibility DetailVisibility => UiState.Visible(Detail.Length > 0);
        public Visibility RetryVisibility => UiState.Visible(Item.Status is MailOutboxStatus.RetryScheduled or MailOutboxStatus.Rejected);
        public Visibility CancelVisibility => UiState.Visible(Item.Status is MailOutboxStatus.Queued or MailOutboxStatus.RetryScheduled or MailOutboxStatus.Rejected);
        public Visibility CheckVisibility => UiState.Visible(Item.Status == MailOutboxStatus.DeliveryUnknown);
        public Visibility ClearVisibility => UiState.Visible(Item.Status is MailOutboxStatus.Sent or MailOutboxStatus.Cancelled or MailOutboxStatus.Unconfirmed);

        internal static string Label(MailOutboxStatus status) => status switch
        {
            MailOutboxStatus.Queued => "排队中",
            MailOutboxStatus.Sending => "正在提交",
            MailOutboxStatus.RetryScheduled => "等待重试",
            MailOutboxStatus.Sent => "服务器已接收",
            MailOutboxStatus.Rejected => "提交失败",
            MailOutboxStatus.DeliveryUnknown => "等待核查",
            MailOutboxStatus.Unconfirmed => "投递未确认",
            _ => "已取消"
        };
    }
}
