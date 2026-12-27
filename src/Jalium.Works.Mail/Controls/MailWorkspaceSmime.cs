using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private FrameworkElement? _smimeSurface;
    private PasswordBox? _smimePassword;

    private void AttachProtection()
    {
        _smimeSurface = GetTemplateChild("PART_SmimeSurface") as FrameworkElement;
        _smimePassword = GetTemplateChild("PART_SmimePassword") as PasswordBox;
        if (_smimeSurface is not null) _smimeSurface.DataContext = _view.Protection;
        _view.OpenSmime.Requery();
        _view.ProtectDraft.Requery();
    }

    private void DetachProtection()
    {
        _view.Protection.Clear();
        _smimeSurface?.ClearValue(DataContextProperty);
        _smimeSurface = null;
        _smimePassword = null;
    }

    private char[] TakePassword()
    {
        if (_smimePassword is null) throw new InvalidOperationException("当前模板缺少个人证书密码输入框。");
        try { return _smimePassword.Password.ToCharArray(); }
        finally { ClearPassword(); }
    }

    private void ClearPassword()
    {
        if (_smimePassword is not null) _smimePassword.Password = "";
    }

    private sealed record QueueRequest(MailAccount Account, MailDraft Draft, int Delay, ImmutableArray<string> Attachments);

    private sealed partial class MailView
    {
        public ProtectionTools Protection { get; }
        public WorksCommand OpenSmime { get; }
        public WorksCommand ProtectDraft { get; }
        private MailSmimeKind Wrapper => _selected?.Message.Smime ?? MailSmimeKind.None;
        public Visibility ProtectedVisibility => UiState.Visible(Wrapper != MailSmimeKind.None);
        public Visibility NormalBodyVisibility => UiState.Visible(Wrapper == MailSmimeKind.None);
        public string ProtectedLabel => Wrapper switch
        {
            MailSmimeKind.Encrypted => "加密邮件",
            MailSmimeKind.Signed => "签名待验证",
            _ => "受保护的邮件"
        };
        public string ProtectionAction => Wrapper switch
        {
            MailSmimeKind.Encrypted => "解密与验签",
            MailSmimeKind.Signed => "验证签名",
            _ => "检查 S/MIME"
        };

        private async Task OpenSmimeAsync()
        {
            if (_selected is not { } selected || Wrapper == MailSmimeKind.None) return;
            await RefreshDeliveryAsync(Token);
            if (_selected != selected || !_owner.IsVisible || _owner._disposed) return;
            await Protection.ReadAsync(Session, selected.Item, Subject, Sender, _delivery.Accounts, _activeAccount);
        }

        private async Task ProtectDraftAsync()
        {
            var request = await PrepareQueueAsync();
            if (!_owner.IsVisible || _owner._disposed) return;
            Protection.Compose(request, HeadingOrDefault(request.Draft.Subject));
        }

        private async Task<QueueRequest> PrepareQueueAsync()
        {
            if (ActiveAccount is not { } account) throw new InvalidOperationException("请先选择发件账户。");
            if (!int.TryParse(DelayMinutes, out int delay) || delay is < 0 or > 10_080)
                throw new InvalidDataException("请输入 0 至 10080 分钟的发送延迟。");
            await FlushAsync(Token);
            await RefreshDeliveryAsync(Token);
            if (_saved is not { } draft || _draft != draft || ActiveAccount != account)
                throw new InvalidOperationException("草稿或发件账户已变更，请重新确认。");
            return new(account, draft, delay, _attachmentPaths);
        }

        private async Task QueueProtectedAsync(QueueRequest request, MailSmimeProtection protection, CancellationToken token)
        {
            await RefreshDeliveryAsync(token);
            if (ActiveAccount != request.Account || _draft != request.Draft || _saved != request.Draft ||
                !request.Attachments.SequenceEqual(_attachmentPaths) ||
                !int.TryParse(DelayMinutes, out var delay) || delay != request.Delay)
                throw new InvalidOperationException("草稿、附件或发件账户已变更，请返回草稿重新确认。");
            await QueueAsync(request, protection, token);
        }
    }
}
