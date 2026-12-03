using System.Collections.ObjectModel;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_LinkManagerSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_LinkNewPassword", Type = typeof(PasswordBox))]
internal sealed class AccessLinkManager : Control, IDisposable
{
    private readonly State _state;
    private FrameworkElement? _surface;
    private PasswordBox? _password;

    static AccessLinkManager() => DefaultStyleKeyProperty.OverrideMetadata(typeof(AccessLinkManager),
        new FrameworkPropertyMetadata(typeof(AccessLinkManager)));

    public AccessLinkManager(WorksDocumentClient client, Uri service, RemoteSpaceFile file, CancellationToken token)
        : this(file.Name, file.Kind == DocumentKind.Pdf, isFolder: false,
            new(async ct => (await client.ListLinksAsync(file.DocumentId, ct)).Links,
                (options, ct) => client.CreateLinkAsync(file.DocumentId, options, ct),
                (id, ct) => client.RevokeLinkAsync(file.DocumentId, id, ct),
                created => WorksSharedDocumentClient.GetLinkAddress(service, created)), token) { }

    public AccessLinkManager(WorksFileSpaceClient client, Uri service, RemoteFileFolder folder, CancellationToken token)
        : this(folder.Name, pdfOnly: false, isFolder: true,
            new(async ct => (await client.ListFolderLinksAsync(folder.Id, ct)).Links,
                (options, ct) => client.CreateFolderLinkAsync(folder.Id, options, ct),
                (id, ct) => client.RevokeFolderLinkAsync(folder.Id, id, ct),
                created => WorksSharedFolderClient.GetLinkAddress(service, created)), token) { }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(State))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LinkRow))]
    private AccessLinkManager(string name, bool pdfOnly, bool isFolder, LinkOperations operations, CancellationToken token)
        => _state = new(this, name, pdfOnly, isFolder, operations, token);

    public override void OnApplyTemplate()
    {
        _password?.Clear();
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_LinkManagerSurface") as FrameworkElement;
        _password = GetTemplateChild("PART_LinkNewPassword") as PasswordBox;
        if (_surface is not null) _surface.DataContext = _state;
    }

    internal Task LoadAsync() => _state.LoadAsync();
    public void Dispose() { _password?.Clear(); _surface?.ClearValue(DataContextProperty); _state.Dispose(); }

    private sealed class State : Bindable, IDisposable
    {
        private readonly AccessLinkManager _owner;
        private readonly LinkOperations _operations;
        private readonly CancellationTokenSource _lifetime;
        private string _subject = "", _days = "7", _status = "";
        private int _audience = 1, _access;
        private bool _download, _busy, _disposed;
        private RemoteCreatedLink? _created;

        internal State(AccessLinkManager owner, string name, bool pdfOnly, bool isFolder, LinkOperations operations, CancellationToken token)
        {
            _owner = owner;
            _operations = operations;
            Name = name;
            ScopeVisibility = UiState.Visible(isFolder);
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            AccessChoices = pdfOnly ? ["查看"] : ["查看", "评论", "编辑"];
            Create = new(() => _ = RunAsync(CreateAsync), () => !_busy);
            Copy = new(CopyLink, () => !_busy && _created is not null);
        }

        public string Name { get; }
        public Visibility ScopeVisibility { get; }
        public string[] AudienceChoices { get; } = ["指定账户", "当前组织", "知道链接的人"];
        public string[] AccessChoices { get; }
        public int AudienceIndex
        {
            get => _audience;
            set { if (Set(ref _audience, value)) Notify(nameof(PersonVisibility)); }
        }
        public int AccessIndex { get => _access; set => Set(ref _access, value); }
        public string Subject { get => _subject; set => Set(ref _subject, value); }
        public string Days { get => _days; set => Set(ref _days, value); }
        public bool Download { get => _download; set => Set(ref _download, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public ObservableCollection<LinkRow> Links { get; } = [];
        public Visibility PersonVisibility => UiState.Visible(AudienceIndex == 0);
        public Visibility CopyVisibility => UiState.Visible(_created is not null);
        public Visibility EmptyVisibility => UiState.Visible(Links.Count == 0);
        public WorksCommand Create { get; }
        public WorksCommand Copy { get; }

        internal Task LoadAsync() => RunAsync(RefreshAsync);

        private async Task RefreshAsync()
        {
            var links = await _operations.List(_lifetime.Token);
            Links.Clear();
            foreach (var link in links)
            {
                string scope = link.Audience switch
                {
                    RemoteLinkAudience.Person => "指定账户", RemoteLinkAudience.Organization => "当前组织", _ => "知道链接的人"
                };
                string permission = link.Access switch { RemoteLinkAccess.Edit => "编辑", RemoteLinkAccess.Comment => "评论", _ => "查看" };
                string detail = $"{link.ExpiresAt.LocalDateTime:yyyy-MM-dd HH:mm} 到期";
                if (link.CanDownload) detail += " · 可下载文件";
                if (link.HasPassword) detail += " · 密码保护";
                if (link.ExpiresAt <= DateTimeOffset.UtcNow) detail = "已到期 · " + detail;
                Links.Add(new($"{scope} · {permission}", detail, new(() => _ = RunAsync(() => RevokeAsync(link.Id)), () => !_busy)));
            }
            Notify(nameof(EmptyVisibility));
        }

        private async Task CreateAsync()
        {
            if ((uint)AudienceIndex >= AudienceChoices.Length || (uint)AccessIndex >= AccessChoices.Length ||
                !double.TryParse(Days, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out double days) ||
                !double.IsFinite(days) || days < 1d / 1440 || days > 90)
            {
                Status = "有效期支持 1 分钟至 90 天，请输入天数。";
                return;
            }
            Guid? subject = null;
            if (AudienceIndex == 0)
            {
                if (!Guid.TryParse(Subject, out var id) || id == Guid.Empty) { Status = "请输入共享账户的主体 ID。"; return; }
                subject = id;
            }
            string? password = _owner._password?.Password;
            _owner._password?.Clear();
            var options = new RemoteLinkOptions((RemoteLinkAudience)AudienceIndex, (RemoteLinkAccess)AccessIndex,
                DateTimeOffset.UtcNow.AddDays(days), Download, subject, string.IsNullOrEmpty(password) ? null : password);
            _created = await _operations.Create(options, _lifetime.Token);
            Notify(nameof(CopyVisibility));
            await RefreshAsync();
            Status = "链接已创建，可以复制。";
        }

        private async Task RevokeAsync(Guid id)
        {
            await _operations.Revoke(id, _lifetime.Token);
            if (_created?.Link.Id == id)
            {
                _created = null;
                Notify(nameof(CopyVisibility));
            }
            await RefreshAsync();
            Status = "已撤销链接。";
        }

        private void CopyLink()
        {
            if (_created is not { } created) return;
            try
            {
                Clipboard.SetText(_operations.GetAddress(created).AbsoluteUri);
                Status = "已复制共享链接。";
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
            {
                Status = "剪贴板暂不可用。";
            }
        }

        private async Task RunAsync(Func<Task> operation)
        {
            if (_busy || _disposed) return;
            _busy = true;
            Requery();
            try { await operation(); }
            catch (WorksSdkException error) { Status = error.Diagnostic.Message; }
            catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is System.Net.Http.HttpRequestException or IOException or OperationCanceledException)
            { Status = "连接未完成，请刷新后重试。"; }
            finally { _busy = false; if (!_disposed) Requery(); }
        }

        private void Requery()
        {
            Create.Requery(); Copy.Requery();
            foreach (var link in Links) link.Revoke.Requery();
        }

        public void Dispose()
        {
            _disposed = true;
            _created = null;
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
    }

    private sealed record LinkOperations(
        Func<CancellationToken, Task<ImmutableArray<RemoteAccessLink>>> List,
        Func<RemoteLinkOptions, CancellationToken, Task<RemoteCreatedLink>> Create,
        Func<Guid, CancellationToken, Task> Revoke,
        Func<RemoteCreatedLink, Uri> GetAddress);

    private sealed record LinkRow(string Title, string Detail, WorksCommand Revoke);
}

[TemplatePart(Name = "PART_LinkAddress", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_LinkOpenPassword", Type = typeof(PasswordBox))]
internal sealed class OpenAccessLinkPrompt : Control
{
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(nameof(Error),
        typeof(string), typeof(OpenAccessLinkPrompt), new PropertyMetadata(""));
    private TextBox? _address;
    private PasswordBox? _password;

    static OpenAccessLinkPrompt() => DefaultStyleKeyProperty.OverrideMetadata(typeof(OpenAccessLinkPrompt),
        new FrameworkPropertyMetadata(typeof(OpenAccessLinkPrompt)));

    public string Error { get => (string)GetValue(ErrorProperty)!; private set => SetValue(ErrorProperty, value); }

    public override void OnApplyTemplate()
    {
        Clear();
        base.OnApplyTemplate();
        _address = GetTemplateChild("PART_LinkAddress") as TextBox;
        _password = GetTemplateChild("PART_LinkOpenPassword") as PasswordBox;
    }

    internal void FocusAddress() { ApplyTemplate(); _address?.Focus(); }

    internal bool TryRead(out Uri? link, out string? password)
    {
        password = null;
        if (!Uri.TryCreate(_address?.Text.Trim(), UriKind.Absolute, out link) ||
            !WorksSharedDocumentClient.TryGetServiceAddress(link, out _) && !WorksSharedFolderClient.TryGetServiceAddress(link, out _))
        {
            Error = "请输入完整的 Jalium Works 共享链接。";
            _address?.Focus();
            return false;
        }
        password = _password?.Password;
        if (string.IsNullOrEmpty(password)) password = null;
        return true;
    }

    internal void Clear()
    {
        _password?.Clear();
        if (_address is not null) _address.Text = "";
    }
}
