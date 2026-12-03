using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal static class DelegationLabels
{
    internal static string[] Audiences { get; } = ["指定账户", "当前组织", "知道链接的人"];
    internal static string[] Access { get; } = ["查看", "评论", "编辑"];

    internal static string Describe(RemoteLinkDelegation grant) =>
        $"{Audiences[(int)grant.AudienceLimit]} · 最高{Access[(int)grant.AccessLimit]}{(grant.CanDownload ? " · 可授权下载" : "")} · {grant.ExpiresAt.LocalDateTime:yyyy-MM-dd HH:mm} 到期";
}

[TemplatePart(Name = "PART_DelegationSurface", Type = typeof(FrameworkElement))]
internal sealed class LinkDelegationManager : Control, IDisposable
{
    private readonly State _state;
    private FrameworkElement? _surface;

    static LinkDelegationManager() => DefaultStyleKeyProperty.OverrideMetadata(typeof(LinkDelegationManager),
        new FrameworkPropertyMetadata(typeof(LinkDelegationManager)));

    internal LinkDelegationManager(WorksDocumentClient client, RemoteSpaceFile file, CancellationToken token)
        : this(file.Name, file.Kind == DocumentKind.Pdf,
            ct => client.ListLinkDelegationsAsync(file.DocumentId, ct),
            (request, ct) => client.GrantLinkDelegationAsync(file.DocumentId, request, ct),
            (id, ct) => client.RevokeLinkDelegationAsync(file.DocumentId, id, ct), token) { }

    internal LinkDelegationManager(WorksFileSpaceClient client, RemoteFileFolder folder, CancellationToken token)
        : this(folder.Name, false,
            ct => client.ListFolderLinkDelegationsAsync(folder.Id, ct),
            (request, ct) => client.GrantFolderLinkDelegationAsync(folder.Id, request, ct),
            (id, ct) => client.RevokeFolderLinkDelegationAsync(folder.Id, id, ct), token) { }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(State))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DelegationRow))]
    private LinkDelegationManager(string name, bool pdfOnly, Func<CancellationToken, Task<RemoteLinkDelegationList>> list,
        Func<RemoteLinkDelegationRequest, CancellationToken, Task<RemoteLinkDelegation>> grant,
        Func<Guid, CancellationToken, Task> revoke, CancellationToken token) =>
        _state = new(name, pdfOnly, list, grant, revoke, token);

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_DelegationSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = _state;
    }

    internal Task LoadAsync() => _state.LoadAsync();

    public void Dispose()
    {
        _surface?.ClearValue(DataContextProperty);
        _state.Dispose();
    }

    private sealed class State : Bindable, IDisposable
    {
        private readonly Func<CancellationToken, Task<RemoteLinkDelegationList>> _list;
        private readonly Func<RemoteLinkDelegationRequest, CancellationToken, Task<RemoteLinkDelegation>> _grant;
        private readonly Func<Guid, CancellationToken, Task> _revoke;
        private readonly CancellationTokenSource _lifetime;
        private readonly CancellationToken _token;
        private string _subject = "", _days = "7", _status = "";
        private int _audience, _access;
        private bool _download, _busy, _disposed;
        private Dictionary<Guid, RemoteLinkDelegation> _current = [];

        internal State(string name, bool pdfOnly, Func<CancellationToken, Task<RemoteLinkDelegationList>> list,
            Func<RemoteLinkDelegationRequest, CancellationToken, Task<RemoteLinkDelegation>> grant,
            Func<Guid, CancellationToken, Task> revoke, CancellationToken token)
        {
            Name = name;
            AccessChoices = pdfOnly ? DelegationLabels.Access[..2] : DelegationLabels.Access;
            _list = list;
            _grant = grant;
            _revoke = revoke;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            _token = _lifetime.Token;
            Grant = new(() => _ = RunAsync(GrantAsync), () => !_busy);
        }

        public string Name { get; }
        public string[] AudienceChoices => DelegationLabels.Audiences;
        public string[] AccessChoices { get; }
        public string Subject { get => _subject; set { if (Set(ref _subject, value)) Notify(nameof(GrantLabel)); } }
        public string Days { get => _days; set => Set(ref _days, value); }
        public int AudienceIndex { get => _audience; set => Set(ref _audience, value); }
        public int AccessIndex { get => _access; set => Set(ref _access, value); }
        public bool CanDownload { get => _download; set => Set(ref _download, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public ObservableCollection<DelegationRow> Rows { get; } = [];
        public Visibility EmptyVisibility => UiState.Visible(Rows.Count == 0);
        public string GrantLabel => Guid.TryParse(Subject, out var id) && _current.ContainsKey(id) ? "更新并撤销原链接" : "授予分享权";
        public WorksCommand Grant { get; }

        internal Task LoadAsync() => RunAsync(RefreshAsync);

        private async Task RefreshAsync()
        {
            var result = await _list(_token);
            if (_disposed) return;
            _current = result.Delegations.ToDictionary(item => item.SubjectId);
            Rows.Clear();
            foreach (var item in result.Delegations)
            {
                string expired = item.ExpiresAt <= DateTimeOffset.UtcNow ? "已到期 · " : "";
                Rows.Add(new(item.SubjectId.ToString("D"), expired + DelegationLabels.Describe(item),
                    new(() => Select(item), () => !_busy),
                    new(() => _ = RunAsync(() => RevokeAsync(item.Id)), () => !_busy)));
            }
            Notify(nameof(GrantLabel));
            Notify(nameof(EmptyVisibility));
        }

        private void Select(RemoteLinkDelegation item)
        {
            Subject = item.SubjectId.ToString("D");
            AudienceIndex = (int)item.AudienceLimit;
            AccessIndex = (int)item.AccessLimit;
            CanDownload = item.CanDownload;
            double remaining = (item.ExpiresAt - DateTimeOffset.UtcNow).TotalDays;
            Days = remaining > 1d / 1440 ? remaining.ToString("0.0000", CultureInfo.InvariantCulture) : "7";
        }

        private async Task GrantAsync()
        {
            if (!Guid.TryParse(Subject, out var subject) || subject == Guid.Empty)
            {
                Status = "请输入同组织账户的主体 ID。";
                return;
            }
            if ((uint)AudienceIndex >= AudienceChoices.Length || (uint)AccessIndex >= AccessChoices.Length ||
                !double.TryParse(Days, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var days) ||
                !double.IsFinite(days) || days < 1d / 1440)
            {
                Status = "请选择权限上限，授权有效期需至少一分钟。";
                return;
            }
            DateTimeOffset expiry;
            try { expiry = DateTimeOffset.UtcNow.AddDays(days); }
            catch (ArgumentOutOfRangeException) { Status = "请输入有效的授权天数。"; return; }
            var previous = _current.GetValueOrDefault(subject);
            var result = await _grant(new(subject, (RemoteLinkAudience)AudienceIndex, (RemoteLinkAccess)AccessIndex,
                expiry, CanDownload, previous?.Id), _token);
            await RefreshAsync();
            Status = previous is null ? "已授予分享权。" : result.Id == previous.Id ? "授权已确认。" : "已更新委派，原链接已失效。";
        }

        private async Task RevokeAsync(Guid id)
        {
            await _revoke(id, _token);
            await RefreshAsync();
            Status = "已撤销委派及随附链接。";
        }

        private async Task RunAsync(Func<Task> work)
        {
            if (_busy || _disposed) return;
            _busy = true;
            Requery();
            try { await work(); }
            catch (WorksSdkException error)
            {
                Status = error.Diagnostic.Message;
                if (error.Diagnostic.Code == "LINK_DELEGATION_CONFLICT")
                {
                    try { await RefreshAsync(); }
                    catch (Exception refresh) when (refresh is WorksSdkException or HttpRequestException or OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
            { Status = "连接未完成，请重试。"; }
            finally
            {
                _busy = false;
                if (!_disposed) Requery();
            }
        }

        private void Requery()
        {
            Grant.Requery();
            foreach (var row in Rows) { row.Edit.Requery(); row.Revoke.Requery(); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
    }

    private sealed record DelegationRow(string Account, string Detail, WorksCommand Edit, WorksCommand Revoke);
}

[TemplatePart(Name = "PART_DelegatedTargets", Type = typeof(ListBox))]
internal sealed class DelegatedTargetPicker : Control
{
    private ListBox? _list;

    static DelegatedTargetPicker() => DefaultStyleKeyProperty.OverrideMetadata(typeof(DelegatedTargetPicker),
        new FrameworkPropertyMetadata(typeof(DelegatedTargetPicker)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DelegatedTargetPicker))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Row))]
    internal DelegatedTargetPicker(IEnumerable<RemoteDelegatedLinkTarget> targets) =>
        Rows = [.. targets.Select(target => new Row(target, target.DocumentKind is null ? "\uE8B7" : "\uE8A5"))];

    public Row[] Rows { get; }
    internal RemoteDelegatedLinkTarget? Selected => (_list?.SelectedItem as Row)?.Target;
    internal event EventHandler? SelectionChanged;

    public override void OnApplyTemplate()
    {
        if (_list is not null) _list.SelectionChanged -= OnSelectionChanged;
        base.OnApplyTemplate();
        _list = GetTemplateChild("PART_DelegatedTargets") as ListBox;
        if (_list is null) return;
        _list.ItemsSource = Rows;
        _list.SelectionChanged += OnSelectionChanged;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => SelectionChanged?.Invoke(this, EventArgs.Empty);

    internal sealed record Row(RemoteDelegatedLinkTarget Target, string Glyph)
    {
        public string Title => Target.Name;
        public string Detail => DelegationLabels.Describe(Target.Delegation);
    }
}
