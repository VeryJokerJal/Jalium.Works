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
            DocumentLinks(client, service, file.DocumentId), token) { }

    public AccessLinkManager(WorksFileSpaceClient client, Uri service, RemoteFileFolder folder, CancellationToken token)
        : this(folder.Name, pdfOnly: false, isFolder: true, FolderLinks(client, service, folder.Id), token) { }

    internal AccessLinkManager(WorksDocumentClient documents, WorksFileSpaceClient files, Uri service,
        RemoteDelegatedLinkTarget target, CancellationToken token)
        : this(target.Name, target.DocumentKind == DocumentKind.Pdf, target.DocumentKind is null,
            target.DocumentKind is null ? FolderLinks(files, service, target.TargetId) : DocumentLinks(documents, service, target.TargetId),
            token, target.Delegation) { }

    private static LinkOperations DocumentLinks(WorksDocumentClient client, Uri service, Guid document) =>
        new(async ct => (await client.ListLinksAsync(document, ct)).Links,
            (options, ct) => client.CreateLinkAsync(document, options, ct),
            (id, ct) => client.RevokeLinkAsync(document, id, ct),
            created => WorksSharedDocumentClient.GetLinkAddress(service, created));

    private static LinkOperations FolderLinks(WorksFileSpaceClient client, Uri service, Guid folder) =>
        new(async ct => (await client.ListFolderLinksAsync(folder, ct)).Links,
            (options, ct) => client.CreateFolderLinkAsync(folder, options, ct),
            (id, ct) => client.RevokeFolderLinkAsync(folder, id, ct),
            created => WorksSharedFolderClient.GetLinkAddress(service, created));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(State))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LinkRow))]
    private AccessLinkManager(string name, bool pdfOnly, bool isFolder, LinkOperations operations, CancellationToken token,
        RemoteLinkDelegation? delegation = null) => _state = new(this, name, pdfOnly, isFolder, operations, token, delegation);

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
        private readonly RemoteLinkDelegation? _delegation;
        private string _subject = "", _days = "7", _status = "";
        private int _audience = 1, _access;
        private bool _download, _busy, _disposed;
        private RemoteCreatedLink? _created;

        internal State(AccessLinkManager owner, string name, bool pdfOnly, bool isFolder, LinkOperations operations, CancellationToken token,
            RemoteLinkDelegation? delegation)
        {
            _owner = owner;
            _operations = operations;
            _delegation = delegation;
            Name = name;
            ScopeVisibility = UiState.Visible(isFolder);
            ScopeText = delegation is null ? "链接包含此文件夹及其子文件夹中你拥有的文件。" :
                "链接覆盖此文件夹及其子文件夹中由目录所有者拥有的文件。";
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            AudienceChoices = delegation is null ? DelegationLabels.Audiences : DelegationLabels.Audiences[..((int)delegation.AudienceLimit + 1)];
            AccessChoices = DelegationLabels.Access[..(Math.Min(pdfOnly ? 1 : 2, (int?)delegation?.AccessLimit ?? 2) + 1)];
            _audience = Math.Min(_audience, AudienceChoices.Length - 1);
            PolicyText = delegation is null ? "" : DelegationLabels.Describe(delegation);
            PolicyVisibility = UiState.Visible(delegation is not null);
            DownloadVisibility = UiState.Visible(delegation?.CanDownload ?? true);
            Create = new(() => _ = RunAsync(CreateAsync), () => !_busy);
            Copy = new(CopyLink, () => !_busy && _created is not null);
        }

        public string Name { get; }
        public Visibility ScopeVisibility { get; }
        public string ScopeText { get; }
        public string PolicyText { get; }
        public Visibility PolicyVisibility { get; }
        public Visibility DownloadVisibility { get; }
        public string[] AudienceChoices { get; }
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
                string scope = DelegationLabels.Audiences.ElementAtOrDefault((int)link.Audience) ?? "未知范围";
                string permission = DelegationLabels.Access.ElementAtOrDefault((int)link.Access) ?? "未知权限";
                string detail = $"{link.ExpiresAt.LocalDateTime:yyyy-MM-dd HH:mm} 到期";
                if (link.CanDownload) detail += " · 可下载文件";
                if (link.HasPassword) detail += " · 密码保护";
                if (link.DelegatedBy is { } creator && _delegation is null) detail += $" · 委派账户 {creator:D}";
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
            var expiry = DateTimeOffset.UtcNow.AddDays(days);
            if (_delegation is { } grant && expiry > grant.ExpiresAt) expiry = grant.ExpiresAt;
            var options = new RemoteLinkOptions((RemoteLinkAudience)AudienceIndex, (RemoteLinkAccess)AccessIndex,
                expiry, Download && (_delegation?.CanDownload ?? true), subject, string.IsNullOrEmpty(password) ? null : password);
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

[TemplatePart(Name = "PART_Mode", Type = typeof(ComboBox))]
internal sealed class SharedLinkOpenPrompt : Control
{
    public static readonly DependencyProperty DetailsProperty = DependencyProperty.Register(nameof(Details), typeof(string),
        typeof(SharedLinkOpenPrompt), new PropertyMetadata(""));

    static SharedLinkOpenPrompt() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SharedLinkOpenPrompt),
        new FrameworkPropertyMetadata(typeof(SharedLinkOpenPrompt)));

    public string Details { get => (string)GetValue(DetailsProperty)!; set => SetValue(DetailsProperty, value); }
    internal bool ReviewSelected => GetTemplateChild("PART_Mode") is ComboBox { SelectedIndex: 1 };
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

    public string Error { get => (string)GetValue(ErrorProperty)!; internal set => SetValue(ErrorProperty, value); }

    public override void OnApplyTemplate()
    {
        Clear();
        base.OnApplyTemplate();
        _address = GetTemplateChild("PART_LinkAddress") as TextBox;
        _password = GetTemplateChild("PART_LinkOpenPassword") as PasswordBox;
    }

    internal void FocusInput(Uri? previous, bool retryPassword)
    {
        ApplyTemplate();
        if (previous is not null && _address is not null) _address.Text = previous.AbsoluteUri;
        if (retryPassword) _password?.Focus();
        else _address?.Focus();
    }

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
