using System.Collections.Immutable;
using System.Security.Cryptography.X509Certificates;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private sealed partial class ProtectionTools : Bindable
    {
        private readonly MailWorkspace _owner;
        private readonly Func<QueueRequest, MailSmimeProtection, CancellationToken, Task> _queue;
        private CancellationTokenSource? _operation;
        private MailWorkspaceSession? _session;
        private MailSmimeView? _preview;
        private MailItem? _item;
        private QueueRequest? _request;
        private ImmutableArray<MailAccount> _accounts = [];
        private int _index = -1;
        private string _notice = "";

        internal ProtectionTools(MailWorkspace owner, Func<QueueRequest, MailSmimeProtection, CancellationToken, Task> queue)
        {
            _owner = owner;
            _queue = queue;
            Back = new(Leave, () => IsOpen && (!Busy || !Composing));
            Sign = new(() => SetMode(false), () => IsOpen && !Busy && Composing);
            Encrypt = new(() => SetMode(true), () => IsOpen && !Busy && Composing);
            ChoosePersonal = new(() => PickCertificate(true), () => IsOpen && !Busy && NeedsKey);
            ChooseRecipients = new(() => PickCertificate(false), () => IsOpen && !Busy && Encrypting);
            Apply = new(() => _ = RunAsync(ApplyAsync), () => IsOpen && !Busy && NeedsKey && _personal is not null &&
                (Composing || SelectedAccount is not null) && (!Encrypting || _recipients.Length != 0));
        }

        public WorksCommand Back { get; }
        public WorksCommand Sign { get; }
        public WorksCommand Encrypt { get; }
        public WorksCommand ChoosePersonal { get; }
        public WorksCommand ChooseRecipients { get; }
        public WorksCommand Apply { get; }
        public bool IsOpen { get; private set; }
        public bool Busy => _operation is not null;
        public bool Editable => !Busy;
        public bool Encrypting { get; private set; }
        public bool SigningOnly => Composing && !Encrypting;
        public bool Verified => _preview?.Signature == MailSignatureState.Verified;
        public bool Caution => _preview is { Encryption: not MailEncryptionState.Locked } && !Verified;
        public string Subject { get; private set; } = "";
        public string Summary { get; private set; } = "";
        public string[] AccountNames { get; private set; } = [];
        public int AccountIndex
        {
            get => _index;
            set
            {
                if (Busy || value < 0 || value >= _accounts.Length || !Set(ref _index, value)) return;
                ForgetFiles();
                _notice = "";
                Refresh();
            }
        }
        public AttachmentRow[] Attachments { get; private set; } = [];

        private Guid? SelectedAccount => (uint)_index < (uint)_accounts.Length ? _accounts[_index].Id : null;
        private bool Composing => _request is not null;
        private bool Locked => _preview?.Encryption is MailEncryptionState.Locked or MailEncryptionState.Failed;
        private bool NeedsKey => Composing || Locked && SelectedAccount is not null;
        public Visibility PanelVisibility => UiState.Visible(IsOpen);
        public Visibility ModeVisibility => UiState.Visible(Composing);
        public Visibility AccountVisibility => UiState.Visible(Locked && !_accounts.IsEmpty);
        public Visibility KeyVisibility => UiState.Visible(NeedsKey);
        public Visibility RecipientVisibility => UiState.Visible(Encrypting);
        public Visibility BodyVisibility => UiState.Visible(_preview?.HasContent == true);
        public Visibility AttachmentVisibility => UiState.Visible(Attachments.Length != 0);
        public Visibility FingerprintVisibility => UiState.Visible(_preview?.SignerFingerprint is not null);
        public Visibility NoticeVisibility => UiState.Visible(Notice.Length > 0);
        public string BackLabel => Composing ? "返回草稿" : "返回邮件";
        public string Title => Composing ? "签名与加密" : "安全阅读";
        public string ApplyLabel => !Composing ? "解密并验证" : Encrypting ? "签名、加密并加入发件箱" : "签名并加入发件箱";
        public string Body => _preview?.Body is { Length: > 0 } body ? body : _preview?.HasContent == true ? "没有可显示的正文。" : "";
        public string Fingerprint => _preview?.SignerFingerprint is { } value ?
            "SHA-256  ·  " + string.Join(" ", value.Chunk(8).Select(group => new string(group))) : "";
        public string Notice => !Busy ? _notice : Composing ? "正在检查证书并准备加入发件箱…" : "正在处理受保护的内容…";
        public string Status => Composing ? Encrypting ? "签名并加密" : "仅签名，内容仍可读" :
            (_preview?.Encryption == MailEncryptionState.Decrypted ? "已解密 · " : "") + (_preview?.Signature switch
            {
                MailSignatureState.Verified => "签名验证通过",
                MailSignatureState.UntrustedCertificate => "证书未获信任",
                MailSignatureState.SenderMismatch => "发件地址不符",
                MailSignatureState.Invalid => "签名无效",
                MailSignatureState.Unsupported => "暂不支持此签名",
                _ => _preview?.Encryption switch
                {
                    MailEncryptionState.Locked => "需要个人证书",
                    MailEncryptionState.Failed => "未能解密",
                    MailEncryptionState.Decrypted => "没有签名",
                    MailEncryptionState.Unsupported => "暂不支持此加密方式",
                    _ => "检查邮件保护"
                }
            });
        public string Details
        {
            get
            {
                if (Composing) return (Encrypting
                    ? "加密正文和附件。每个收件和抄送地址需一张可信公钥证书，不能密送。"
                    : "签名用于验证正文和附件的完整性。") +
                    "主题、地址和本地草稿仍可见。入队后按计划发送。";
                if (Locked && _accounts.IsEmpty) return "请先在邮箱中添加接收此邮件的账户，再使用该账户的个人证书解密。";
                if (_preview is null) return "仅在本机检查签名与证书。";
                string detail = _preview.Signature == MailSignatureState.UntrustedCertificate
                    ? "签名完整，发件地址匹配。证书未通过离线校验，请先核实来源。" : _preview.Detail;
                if (_preview.HasContent) detail += " 关闭即清除预览。";
                if (!Verified && !_preview.Attachments.IsEmpty) detail += " 附件已禁用。";
                if (!_preview.Notices.IsEmpty) detail += " " + string.Join(" ", _preview.Notices);
                return detail;
            }
        }

        internal Task ReadAsync(MailWorkspaceSession session, MailItem item, string subject, string sender,
            ImmutableArray<MailAccount> accounts, Guid? active)
        {
            Clear();
            _session = session;
            _item = item;
            Subject = subject;
            Summary = "发件人　" + sender;
            _accounts = accounts.Where(account => item.AccountId is null || account.Id == item.AccountId).ToImmutableArray();
            AccountNames = _accounts.Select(account => account.Address).ToArray();
            _index = _accounts.IsEmpty ? -1 : Math.Max(0, Array.FindIndex(_accounts.ToArray(), account => account.Id == active));
            Show();
            return RunAsync(token => InspectAsync(null, null, token));
        }

        internal void Compose(QueueRequest request, string subject)
        {
            Clear();
            _request = request;
            Subject = subject;
            var (account, draft, delay, paths) = request;
            Summary = "发件人　" + account.Address + "\n收件人　" + (draft.To.Length == 0 ? "未填写" : draft.To) +
                (draft.Cc.Length > 0 ? "\n抄送　" + draft.Cc : "") + (draft.Bcc.Length > 0 ? "\n密送　" + draft.Bcc : "") +
                (paths.IsEmpty ? "" : "\n附件　" + string.Join("、", paths.Select(Path.GetFileName))) +
                (delay == 0 ? "\n入队后即可发送" : $"\n入队后延迟 {delay} 分钟发送");
            Show();
            _owner.FocusMailPart("SmimeSign");
        }

        private async Task InspectAsync(Guid? account, X509Certificate2? certificate, CancellationToken token)
        {
            if (_session is null || _item is null) return;
            var view = await _session.OpenSmimeAsync(_item.Id, account, certificate, cancellationToken: token);
            if (token.IsCancellationRequested) { view.Dispose(); return; }
            _preview?.Dispose();
            _preview = view;
            if (!Locked) ForgetFiles();
            if (Verified)
                Attachments = view.Attachments.Select(part => new AttachmentRow(part.Name, part.MediaType,
                    new(() => _ = RunAsync(ct => SaveAsync(view, part, ct)), () => !Busy && _preview == view && Verified))).ToArray();
            StartReading();
        }

        private void StartReading()
        {
            if (_owner.GetTemplateChild("PART_SmimeScroll") is ScrollViewer scroll) scroll.ScrollToVerticalOffset(0);
            _owner.FocusMailPart("SmimeBack");
        }

        private async Task SaveAsync(MailSmimeView view, MailAttachment part, CancellationToken token)
        {
            if (await _owner.SaveFileAsync("将受保护的附件另存为明文", part.Name, "所有文件|*.*", async output =>
                {
                    token.ThrowIfCancellationRequested();
                    await view.CopyAttachmentAsync(part.Index, output, token);
                    token.ThrowIfCancellationRequested();
                }) && !token.IsCancellationRequested) _notice = "已另存明文附件。";
        }

        private void SetMode(bool encrypt)
        {
            if (Encrypting == encrypt) return;
            Encrypting = encrypt;
            _recipients = [];
            _notice = "";
            _owner.ClearPassword();
            Refresh();
        }

        private async Task RunAsync(Func<CancellationToken, Task> action)
        {
            if (!IsOpen || Busy) return;
            using var op = CancellationTokenSource.CreateLinkedTokenSource(_owner._lifetime.Token);
            _operation = op;
            _notice = "";
            Refresh();
            try { await action(op.Token); }
            catch (OperationCanceledException) when (op.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or
                KeyNotFoundException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {
                if (_operation != op) return;
                _notice = error is InvalidDataException or InvalidOperationException ? error.Message :
                    "无法完成操作。请检查文件权限、证书格式和账户后重试。";
                if (NeedsKey) FocusRetry();
                else _owner.FocusMailPart("SmimeBack");
            }
            finally
            {
                if (_operation == op)
                {
                    _operation = null;
                    Refresh();
                }
            }
        }

        private void FocusRetry() => _owner.Dispatcher.BeginInvoke(() =>
        {
            if (!IsOpen || Busy || !NeedsKey || !_owner.IsVisible || _notice.Length == 0) return;
            _owner.UpdateLayout();
            _owner._smimePassword?.Focus();
            if (_owner.GetTemplateChild("PART_SmimeScroll") is ScrollViewer scroll)
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
            _owner._smimePassword?.BringIntoView();
        });

        private void Show()
        {
            IsOpen = true;
            Notify(nameof(IsOpen));
            Refresh();
            StartReading();
        }

        private void Leave()
        {
            bool draft = Composing;
            Clear();
            _owner.FocusMailPart(draft ? "ProtectDraft" : "OpenSmime");
        }

        internal void Clear()
        {
            if (!IsOpen) { _owner.ClearPassword(); return; }
            IsOpen = false;
            var operation = _operation;
            _operation = null;
            operation?.Cancel();
            ForgetFiles();
            _preview?.Dispose();
            _preview = null;
            _session = null;
            _request = null;
            _item = null;
            Subject = Summary = _notice = "";
            _accounts = [];
            _index = -1;
            AccountNames = [];
            Attachments = [];
            Encrypting = false;
            Notify(nameof(IsOpen));
            Refresh();
        }

        private void Refresh()
        {
            foreach (var property in new[] { nameof(PanelVisibility), nameof(ModeVisibility), nameof(AccountVisibility),
                nameof(KeyVisibility), nameof(RecipientVisibility), nameof(BodyVisibility), nameof(AttachmentVisibility),
                nameof(FingerprintVisibility), nameof(NoticeVisibility), nameof(Title), nameof(BackLabel), nameof(Subject),
                nameof(Summary), nameof(Status), nameof(Details), nameof(Body), nameof(Fingerprint), nameof(Notice),
                nameof(PersonalLabel), nameof(RecipientLabel), nameof(ApplyLabel), nameof(Verified), nameof(Caution),
                nameof(SigningOnly), nameof(Encrypting), nameof(Editable), nameof(AccountNames), nameof(AccountIndex),
                nameof(Attachments) }) Notify(property);
            foreach (var command in new[] { Back, Sign, Encrypt, ChoosePersonal, ChooseRecipients, Apply }) command.Requery();
            foreach (var row in Attachments) row.Save.Requery();
        }
    }
}
