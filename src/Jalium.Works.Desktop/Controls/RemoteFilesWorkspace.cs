using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_FileSpaceSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_FileSpaceToken", Type = typeof(PasswordBox))]
[TemplatePart(Name = "PART_DocumentSearch", Type = typeof(WorksDocumentSearch))]
[TemplatePart(Name = "PART_DevicePanel", Type = typeof(WorksDevicePanel))]
internal sealed partial class RemoteFilesWorkspace : Control, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly View _view;
    private FrameworkElement? _surface;
    private PasswordBox? _password;
    private bool _disposed;

    static RemoteFilesWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(RemoteFilesWorkspace), new FrameworkPropertyMetadata(typeof(RemoteFilesWorkspace)));

    // The search control is instantiated only by the deferred file-space template.
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(WorksDocumentSearch))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(WorksDevicePanel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Choice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FileRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OfflineRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(UploadRow))]
    public RemoteFilesWorkspace(string workspaceDirectory, Func<string, WorkspaceFileOrigin, Task> openCopy,
        Func<Stream, WorksOfflineFile, CancellationToken, Task> openOffline,
        Func<WorksOfflineFileCache, WorksOfflineFile, CancellationToken, Task> openOfflineEditing, Action<WorksOfflineCatalog> applyOfflineCatalog,
        Func<WorksOfflineFile, Task<bool>> confirmOfflineRemoval, Func<SharedDocumentConnection, CancellationToken, Task> openSharedEditor,
        Func<Stream, string, SharedDocumentPreview, CancellationToken, Task> openSharedPreview,
        Func<Stream, string, RemoteDocumentVersion, CancellationToken, Task> openHistorySnapshot,
        Func<Stream, string, RemoteDocumentVersion, CancellationToken, Task> openConflictCopy)
    {
        _openSharedEditor = openSharedEditor;
        _openSharedPreview = openSharedPreview;
        _openHistorySnapshot = openHistorySnapshot;
        _openConflictCopy = openConflictCopy;
        _view = new(this, workspaceDirectory, openCopy, openOffline, openOfflineEditing, applyOfflineCatalog, confirmOfflineRemoval, _lifetime.Token);
        Unloaded += OnUnloaded;
    }

    public object TemplateState => _view;
    internal void ReloadOfflineCatalog() => _view.ReloadOfflineCatalog();

    public override void OnApplyTemplate()
    {
        AttachDevices(null);
        DetachSearch();
        _password?.Clear();
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_FileSpaceSurface") as FrameworkElement;
        _password = GetTemplateChild("PART_FileSpaceToken") as PasswordBox;
        if (_surface is not null && !_disposed) _surface.DataContext = TemplateState;
        if (!_disposed) AttachDevices(GetTemplateChild("PART_DevicePanel") as WorksDevicePanel);
        if (!_disposed && GetTemplateChild("PART_DocumentSearch") is WorksDocumentSearch panel)
        {
            _search = panel;
            panel.OpenRequested += SearchOpenRequested;
            _view.BindSearch();
        }
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e) => _password?.Clear();

    private string TakePassword()
    {
        string value = _password?.Password ?? "";
        _password?.Clear();
        return value;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AttachDevices(null);
        DetachSearch();
        Unloaded -= OnUnloaded;
        _password?.Clear();
        _surface?.ClearValue(DataContextProperty);
        _lifetime.Cancel();
        _view.Dispose();
        _lifetime.Dispose();
    }

    private enum FileList { Personal, Shared, Favorite, Recent, Trash, Team }
    private sealed record Choice(string Title, string Icon, string AccessibleName, bool IsCurrent, WorksCommand Open);
    private sealed record FileRow(string Title, string Detail, string Icon, string AccessibleName, bool IsCurrent, WorksCommand Open);

    private sealed partial class View : Bindable, IDisposable
    {
        private static readonly TimeSpan OperationTimeout = TimeSpan.FromMinutes(2);
        private readonly RemoteFilesWorkspace _owner;
        private readonly string _copyDirectory;
        private readonly Func<string, WorkspaceFileOrigin, Task> _openCopy;
        private readonly CancellationToken _lifetime;
        private HttpClient? _http;
        private WorksFileSpaceClient? _files;
        private WorksDocumentClient? _documents;
        private CancellationTokenSource? _operation;
        private RemoteFileSpaceSnapshot? _snapshot;
        private RemoteSpaceFile? _selected;
        private Guid? _team, _folder, _destinationTeam, _destinationFolder;
        private bool _organizing, _choosingDestination;
        private FileList _list = FileList.Personal;
        private string _endpoint = "http://127.0.0.1:5184/", _profile = "default", _status = "", _query = "", _newName = "", _fileName = "", _subject = "";

        internal View(RemoteFilesWorkspace owner, string workspaceDirectory, Func<string, WorkspaceFileOrigin, Task> openCopy,
            Func<Stream, WorksOfflineFile, CancellationToken, Task> openOffline,
            Func<WorksOfflineFileCache, WorksOfflineFile, CancellationToken, Task> openOfflineEditing, Action<WorksOfflineCatalog> applyOfflineCatalog,
            Func<WorksOfflineFile, Task<bool>> confirmOfflineRemoval, CancellationToken lifetime)
        {
            _owner = owner;
            _copyDirectory = Path.Combine(workspaceDirectory, "ServiceCopies");
            _openCopy = openCopy;
            _lifetime = lifetime;
            _offlineCache = new(Path.Combine(workspaceDirectory, "OfflineFiles"));
            _uploadDirectory = Path.Combine(workspaceDirectory, "PendingUploads");
            _openOffline = openOffline;
            _openOfflineEditing = openOfflineEditing;
            _applyOfflineCatalog = applyOfflineCatalog;
            _confirmOfflineRemoval = confirmOfflineRemoval;
            ToggleOffline = Command(ToggleOfflineAsync, () => true);
            SaveOffline = Command(PinOfflineAsync, () => ActiveFile && _files is not null);
            SyncOffline = Command(SyncOfflineAsync, () => _files is not null && OfflineRows.Length != 0);
            Connect = Command(ConnectAsync, () => _http is null);
            OrganizationLogin = new(() => _ = RunAsync(ConnectOrganizationAsync, useTimeout: false),
                () => _http is null && _operation is null);
            Devices = Command(OpenDevicesAsync, () => _documents is not null && DeviceDirectory is null);
            BackToFiles = new(() => ShowDirectory(null), () => _operation is null && DeviceDirectory is not null);
            Disconnect = Command(DisconnectAsync, () => _http is not null);
            Cancel = new(() => _operation?.Cancel(), () => _operation is not null);
            Refresh = Command(RefreshAsync, () => _files is not null);
            Upload = Command(UploadAsync, () => _files is not null && InFolderView);
            OpenSnapshot = Command(OpenSnapshotAsync, () => ActiveFile);
            OpenLocal = Command(token => FetchCopyAsync(openInEditor: true, token), () => ActiveFile);
            Download = Command(token => FetchCopyAsync(openInEditor: false, token), () => ActiveFile);
            History = new(() => _ = RunAsync(ShowHistoryAsync, useTimeout: false), () => ActiveFile && _documents is not null && _operation is null);
            Approvals = new(() => _ = RunAsync(token => OpenApprovalsAsync(_selected!.DocumentId, token), useTimeout: false),
                () => ActiveFile && _documents is not null && _operation is null);
            Inbox = new(() => _ = RunAsync(OpenInboxAsync, useTimeout: false), () => _http is not null && _operation is null);
            Administration = new(() => _ = RunAsync(OpenAdministrationAsync, useTimeout: false),
                () => _snapshot?.CanAdministerService == true && _documents is not null && _operation is null);
            ReviewTasks = new(() => _ = RunAsync(token => OpenReviewTasksAsync(token), useTimeout: false),
                () => _http is not null && _operation is null);
            Favorite = Command(token => WithSelectedAsync((file, ct) => ChangeAsync(new SetRemoteFileFavorite(file.DocumentId, !file.Favorite), ct), token), () => ActiveFile);
            Rename = Command(token => WithSelectedAsync((file, ct) => ChangeAsync(new MoveRemoteFile(file.DocumentId, file.TeamId, file.FolderId, FileName), ct), token), () => OwnActiveFile);
            Trash = Command(token => WithSelectedAsync((file, ct) => ChangeAsync(new SetRemoteFileTrash(file.DocumentId, true), ct), token), () => OwnActiveFile);
            Restore = Command(RestoreAsync, () => _selected?.TrashedAt is not null);
            Export = Command(ExportAsync, () => _selected?.Role == RemoteDocumentRole.Owner);
            ShareRead = Command(token => SetShareAsync(RemoteDocumentRole.Reader, token), () => OwnActiveFile);
            ShareEdit = Command(token => SetShareAsync(RemoteDocumentRole.Editor, token), () => OwnActiveFile);
            Revoke = Command(token => SetShareAsync(null, token), () => OwnActiveFile);
            ManageLinks = Command(ManageLinksAsync, () => OwnActiveFile);
            ManageFolderLinks = Command(ManageFolderLinksAsync, () => CurrentFolder?.CanManage == true);
            DelegateDocumentLinks = Command(DelegateDocumentLinksAsync, () => OwnActiveFile);
            DelegateFolderLinks = Command(DelegateFolderLinksAsync, () => CurrentFolder?.CanManage == true);
            ReceivedDelegations = Command(OpenReceivedDelegationsAsync, () => _snapshot is { ReceivedLinkDelegations.IsDefaultOrEmpty: false });
            OpenLink = new(() => _ = OpenLinkFromWorkspaceAsync(null), () => _operation is null);
            ChooseMove = new(() =>
            {
                _choosingDestination = !_choosingDestination;
                _destinationTeam = _selected?.TeamId;
                _destinationFolder = _selected?.FolderId;
                Rebuild();
            }, () => OwnActiveFile && _operation is null);
            Move = Command(token => WithSelectedAsync((file, ct) => ChangeAsync(new MoveRemoteFile(file.DocumentId, _destinationTeam, _destinationFolder, FileName), ct), token), () => OwnActiveFile && _choosingDestination);
            Parent = new(GoParent, () => _operation is null && _folder is not null);
            Organize = new(() => { _organizing = !_organizing; NewName = CurrentFolder?.Name ?? ""; Rebuild(); }, () => _operation is null && _files is not null);
            CreateTeam = Command(CreateTeamAsync, () => _files is not null);
            CreateFolder = Command(CreateFolderAsync, () => ManageCurrentPlace);
            RenameFolder = Command(token => CurrentFolder is { } folder ? ChangeAsync(new RenameRemoteFileFolder(folder.Id, NewName), token) : Task.CompletedTask, () => CurrentFolder?.CanManage == true);
            DeleteFolder = Command(DeleteFolderAsync, () => CurrentFolder?.CanManage == true && _snapshot is { } view &&
                !view.Folders.Any(value => value.ParentId == _folder) && !view.Files.Any(value => value.FolderId == _folder));
            AddMember = Command(token => ChangeMemberAsync(true, token), () => CurrentTeam?.CanManage == true);
            RemoveMember = Command(token => ChangeMemberAsync(false, token), () => CurrentTeam?.CanManage == true);
        }

        public WorksCommand Connect { get; }
        public WorksCommand Disconnect { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Refresh { get; }
        public WorksCommand Upload { get; }
        public WorksCommand OpenSnapshot { get; }
        public WorksCommand OpenLocal { get; }
        public WorksCommand Download { get; }
        public WorksCommand History { get; }
        public WorksCommand Approvals { get; }
        public WorksCommand Inbox { get; }
        public WorksCommand Administration { get; }
        public WorksCommand ReviewTasks { get; }
        public WorksCommand Favorite { get; }
        public WorksCommand Rename { get; }
        public WorksCommand Trash { get; }
        public WorksCommand Restore { get; }
        public WorksCommand Export { get; }
        public WorksCommand ShareRead { get; }
        public WorksCommand ShareEdit { get; }
        public WorksCommand Revoke { get; }
        public WorksCommand ChooseMove { get; }
        public WorksCommand Move { get; }
        public WorksCommand Parent { get; }
        public WorksCommand Organize { get; }
        public WorksCommand CreateTeam { get; }
        public WorksCommand CreateFolder { get; }
        public WorksCommand RenameFolder { get; }
        public WorksCommand DeleteFolder { get; }
        public WorksCommand AddMember { get; }
        public WorksCommand RemoveMember { get; }

        public string Endpoint { get => _endpoint; set => Set(ref _endpoint, value ?? ""); }
        public string Profile { get => _profile; set => Set(ref _profile, value ?? ""); }
        public Visibility CredentialProfileVisibility => UiState.Visible(OperatingSystem.IsWindows());
        public string CredentialHint => OperatingSystem.IsWindows()
            ? "连接成功后，令牌保存在 Windows 凭据管理器中。同名配置可再次使用该令牌。"
            : "令牌仅用于本次连接，断开连接后需要重新输入。";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Query { get => _query; set { if (Set(ref _query, value ?? "")) Rebuild(); } }
        public string NewName { get => _newName; set => Set(ref _newName, value ?? ""); }
        public string FileName { get => _fileName; set => Set(ref _fileName, value ?? ""); }
        public string Subject { get => _subject; set => Set(ref _subject, value ?? ""); }
        public string SubjectId => _snapshot?.SubjectId.ToString("D") ?? "";
        public string MemberIds => CurrentTeam is { Members.IsEmpty: false } team ? string.Join("\n", team.Members.Select(id => id.ToString("D"))) : "暂无其他成员";
        public string SelectedTitle => _selected?.Name ?? "";
        public string SelectedMeta => _selected is { } file ? $"{Role(file.Role)} · 修订 {file.DocumentRevision} · {Bytes(file.Bytes)}" : "";
        public string SelectedDate => _selected?.ModifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
        public string SelectedId => _selected?.DocumentId.ToString("D") ?? "";
        public string FavoriteLabel => _selected?.Favorite == true ? "取消收藏" : "收藏文件";
        public string Heading => CurrentFolder?.Name ?? CurrentTeam?.Name ?? _list switch
        {
            FileList.Shared => "与我共享", FileList.Favorite => "收藏", FileList.Recent => "最近打开", FileList.Trash => "回收站", _ => "个人文件"
        };
        public string Count => $"{Rows.Length} 项";
        public Visibility LoginVisible => UiState.Visible(!_showOffline && _snapshot is null);
        public Visibility BrowserVisible => UiState.Visible(!_showOffline && _snapshot is not null && DeviceDirectory is null);
        public Visibility TitleActions => BrowserVisible;
        public Visibility AdministrationVisible => UiState.Visible(_snapshot?.CanAdministerService == true);
        public Visibility BusyVisible => UiState.Visible(_operation is not null);
        public Visibility EmptyList => UiState.Visible(Rows.Length == 0);
        public Visibility SelectionVisible => UiState.Visible(_selected is not null && !_organizing);
        public Visibility EmptySelection => UiState.Visible(_selected is null && !_organizing);
        public Visibility OrganizerVisible => UiState.Visible(_organizing);
        public Visibility MembersVisible => UiState.Visible(CurrentTeam?.CanManage == true);
        public Visibility FolderActionVisible => UiState.Visible(ManageCurrentPlace);
        public Visibility FolderSelected => UiState.Visible(!_showOffline && CurrentFolder?.CanManage == true);
        public Visibility ParentVisible => UiState.Visible(_folder is not null);
        public Visibility OpenVisible => UiState.Visible(ActiveFile);
        public Visibility OwnerControls => UiState.Visible(OwnActiveFile);
        public Visibility OwnerExport => UiState.Visible(_selected?.Role == RemoteDocumentRole.Owner);
        public Visibility RestoreVisible => UiState.Visible(_selected?.TrashedAt is not null);
        public Visibility DestinationVisible => UiState.Visible(_choosingDestination);
        public Choice[] Lists { get; private set; } = [];
        public Choice[] Destinations { get; private set; } = [];
        public FileRow[] Rows { get; private set; } = [];

        private bool ActiveFile => _selected is { TrashedAt: null };
        private bool OwnActiveFile => _selected is { TrashedAt: null, Role: RemoteDocumentRole.Owner };
        private bool InFolderView => _list is FileList.Personal or FileList.Team;
        private bool ManageCurrentPlace => InFolderView && (_list == FileList.Personal || CurrentTeam?.CanManage == true);
        private RemoteFileTeam? CurrentTeam => _snapshot?.Teams.FirstOrDefault(value => value.Id == _team);
        private RemoteFileFolder? CurrentFolder => _snapshot?.Folders.FirstOrDefault(value => value.Id == _folder);

        private async Task ConnectAsync(CancellationToken token)
        {
            var address = ServiceAddress();
            string password = _owner.TakePassword();
            bool persistent = OperatingSystem.IsWindows();
            if (!persistent && password.Length == 0)
                throw new InvalidOperationException("请输入本次连接的服务令牌。");
            string profile = Profile.Trim();
            var credentials = persistent ? WorksServiceCredentials.OpenWindows(address, profile) : new(address, new TemporaryCredential(), profile);
            var authentication = persistent && password.Length != 0 ? new WorksServiceCredentials(address, new TemporaryCredential(), profile) : credentials;
            if (password.Length != 0)
                await authentication.SaveAsync(password, token);
            WorksDeviceSession? session;
            try
            {
                session = await WorksDeviceSession.SignInAsync(authentication, DeviceName.Trim(), token);
            }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "SERVICE_404")
            {
                // Servers predating the device endpoint accept the service key directly.
                session = null;
            }
            await ConnectAccountAsync(session, session?.Credentials ?? authentication,
                ReferenceEquals(authentication, credentials) ? null : ct => credentials.SaveAsync(password, ct), token);
        }

        private async Task OpenAdministrationAsync(CancellationToken token)
        {
            if (_documents is not { } client || _snapshot is not { CanAdministerService: true } account ||
                Window.GetWindow(_owner) is not WorksWindow window) return;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var board = await ReadBoardAsync(lifetime.Token);
            double width = Math.Min(870, Math.Max(430, window.ActualWidth - 52));
            var panel = new WorksServiceConsole
            {
                Snapshot = board, Width = width - 54, Height = Math.Clamp(window.ActualHeight - 230, 300, 510)
            };
            var dialog = new ContentDialog
            {
                Title = "服务控制台", Content = panel, Width = width,
                CloseButtonText = "关闭"
            };
            Task pending = Task.CompletedTask;
            void Requested(object? sender, WorksAdministrationRequestEventArgs args) => pending = UpdateAsync(args.Change);
            panel.Requested += Requested;
            using var close = token.Register(() => _ = _owner.Dispatcher.BeginInvoke(dialog.Hide));
            try { await window.ShowContentDialogAsync(dialog); }
            finally
            {
                panel.Requested -= Requested;
                lifetime.Cancel();
                await pending;
                panel.Snapshot = null;
            }

            async Task<RemoteAdministration> ReadBoardAsync(CancellationToken ct)
            {
                var result = await client.GetAdministrationAsync(ct);
                if (result.TenantId != account.TenantId || result.SubjectId != account.SubjectId)
                    throw new InvalidDataException("服务账户发生变化，请重新连接文件空间。");
                return result;
            }

            async Task UpdateAsync(RemotePolicyChange? change)
            {
                var ct = lifetime.Token;
                try
                {
                    if (change is not null) await client.ApplyPolicyAsync(change, ct);
                    var next = await ReadBoardAsync(ct);
                    if (!ct.IsCancellationRequested) panel.Snapshot = next;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or WorksSdkException
                    or IOException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    if (!ct.IsCancellationRequested)
                        panel.ReportFailure(error is WorksSdkException sdk ? sdk.Diagnostic.Message : "未能核实服务状态。");
                }
            }
        }

        private void DisconnectNow()
        {
            if (_deviceSession is { } device) _ = device.DisposeAsync();
            _deviceSession = null;
            _http?.Dispose();
            _http = null;
            _shareCredentials = null;
            _files = null;
            _documents = null;
            _snapshot = null;
            ShowDirectory(null);
            SetUploadQueue([]);
            _selected = null;
            _team = _folder = null;
            _list = FileList.Personal;
            _organizing = _choosingDestination = false;
            FileName = NewName = Subject = Query = "";
            Status = "已断开服务连接。";
            Rebuild();
        }

        private async Task RefreshAsync(CancellationToken token)
        {
            if (_files is { } files)
            {
                ApplySnapshot(await files.GetAsync(token));
                await LoadUploadQueueAsync(token);
            }
        }

        private void ApplySnapshot(RemoteFileSpaceSnapshot next)
        {
            var id = _selected?.DocumentId;
            _snapshot = next;
            _selected = id.HasValue ? next.Files.FirstOrDefault(value => value.DocumentId == id) : null;
            FileName = _selected?.Name ?? "";
            if (_team is { } team && !next.Teams.Any(value => value.Id == team))
            { _team = _folder = null; _list = FileList.Personal; }
            if (_folder is { } folder && !next.Folders.Any(value => value.Id == folder)) _folder = null;
            Rebuild();
        }

        private void Navigate(FileList list, Guid? team = null, Guid? parent = null)
        {
            _list = list;
            _team = team;
            _folder = parent;
            _selected = null;
            _choosingDestination = _organizing = false;
            FileName = NewName = Subject = Query = "";
            Rebuild();
        }

        private void GoParent()
        {
            var parent = CurrentFolder?.ParentId;
            Navigate(_list, _team, parent);
        }

        private void Select(RemoteSpaceFile file)
        {
            _selected = file;
            _choosingDestination = _organizing = false;
            FileName = file.Name;
            Subject = "";
            Rebuild();
        }

        private void Rebuild()
        {
            var snapshot = _snapshot;
            BindSearch();
            Lists = snapshot is null ? [] : [
                Nav(FileList.Personal, "个人文件", "\uE8B7"), Nav(FileList.Shared, "与我共享", "\uE72D"),
                Nav(FileList.Favorite, "收藏", "\uE734"), Nav(FileList.Recent, "最近打开", "\uE81C"), Nav(FileList.Trash, "回收站", "\uE74D"),
                .. snapshot.Teams.Select(team => new Choice(team.Name, "\uE716", "团队 " + team.Name, _list == FileList.Team && _team == team.Id,
                    new(() => Navigate(FileList.Team, team.Id), () => _operation is null)))];
            if (snapshot is null) { Rows = []; Destinations = []; }
            else
            {
                var folders = !InFolderView ? [] : snapshot.Folders.Where(folder => folder.TeamId == _team && folder.ParentId == _folder && Matches(folder.Name))
                    .Select(folder => new FileRow(folder.Name, "文件夹", "\uE8B7", "打开文件夹 " + folder.Name, false,
                        new(() => Navigate(_list, _team, folder.Id), () => _operation is null)));
                var files = snapshot.Files.Where(value => ShowFile(value) && Matches(value.Name));
                if (_list == FileList.Recent) files = files.OrderByDescending(file => file.LastOpenedAt);
                if (_list == FileList.Trash) files = files.OrderByDescending(file => file.TrashedAt);
                Rows = [.. folders, .. files.Select(file => new FileRow(file.Name, $"{Role(file.Role)} · {Bytes(file.Bytes)}" + (file.Favorite ? " · 已收藏" : ""),
                    Glyph(file.Kind), "选择文件 " + file.Name, _selected?.DocumentId == file.DocumentId, new(() => Select(file), () => _operation is null)))];
                Destinations = _choosingDestination ? [Destination("个人文件", null, null),
                    .. snapshot.Teams.Select(team => Destination("团队 " + team.Name, team.Id, null)),
                    .. snapshot.Folders.Select(folder => Destination(FolderPath(snapshot, folder), folder.TeamId, folder.Id))] : [];
            }
            foreach (var name in new[] { nameof(Lists), nameof(Destinations), nameof(Rows), nameof(Heading), nameof(Count), nameof(SubjectId), nameof(MemberIds),
                nameof(SelectedTitle), nameof(SelectedMeta), nameof(SelectedDate), nameof(SelectedId), nameof(FavoriteLabel), nameof(LoginVisible), nameof(BrowserVisible), nameof(TitleActions),
                nameof(BusyVisible), nameof(EmptyList), nameof(SelectionVisible), nameof(EmptySelection), nameof(OrganizerVisible), nameof(MembersVisible),
                nameof(FolderActionVisible), nameof(FolderSelected), nameof(ParentVisible), nameof(OpenVisible), nameof(OwnerControls), nameof(OwnerExport), nameof(RestoreVisible),
                nameof(ReceivedDelegationsVisibility), nameof(AdministrationVisible),
                nameof(DestinationVisible) }) Notify(name);
            Requery();
        }

        private bool ShowFile(RemoteSpaceFile file) => _list == FileList.Trash ? file.TrashedAt.HasValue : file.TrashedAt is null && (_list switch
        {
            FileList.Personal => file.Role == RemoteDocumentRole.Owner && file.TeamId is null && file.FolderId == _folder,
            FileList.Shared => file.Role != RemoteDocumentRole.Owner,
            FileList.Favorite => file.Favorite,
            FileList.Recent => file.LastOpenedAt.HasValue,
            FileList.Team => file.TeamId == _team && file.FolderId == _folder,
            _ => false
        });

        private bool Matches(string value) => value.Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase);
        private Choice Nav(FileList list, string name, string glyph) => new(name, glyph, name, _list == list, new(() => Navigate(list), () => _operation is null));

        private Choice Destination(string name, Guid? team, Guid? folder) => new(name, "\uE8B7", "移到 " + name,
            _destinationTeam == team && _destinationFolder == folder, new(() => { _destinationTeam = team; _destinationFolder = folder; Rebuild(); }, () => _operation is null));

        private static string FolderPath(RemoteFileSpaceSnapshot snapshot, RemoteFileFolder folder)
        {
            var parts = new Stack<string>();
            parts.Push(folder.Name);
            Guid? parent = folder.ParentId;
            for (int depth = 0; parent is { } id && depth < 32; depth++)
            {
                var next = snapshot.Folders.FirstOrDefault(value => value.Id == id);
                if (next is null) break;
                parts.Push(next.Name);
                parent = next.ParentId;
            }
            parts.Push(folder.TeamId is { } team ? snapshot.Teams.FirstOrDefault(value => value.Id == team)?.Name ?? "团队" : "个人文件");
            return string.Join(" / ", parts);
        }

        private async Task<RemoteFileSpaceResult> ChangeAsync(RemoteFileSpaceChange change, CancellationToken token)
        {
            var (files, state) = (_files ?? throw NotConnected(), _snapshot ?? throw NotConnected());
            var result = await files.ApplyAsync(new(state.Revision, change), token);
            await RefreshAsync(token);
            Status = "已更新文件空间。";
            return result;
        }

        private Task WithSelectedAsync(Func<RemoteSpaceFile, CancellationToken, Task> action, CancellationToken token) =>
            _selected is { } file ? action(file, token) : Task.CompletedTask;

        private async Task RestoreAsync(CancellationToken token)
        {
            if (_selected is not { } file) return;
            var result = await ChangeAsync(new SetRemoteFileTrash(file.DocumentId, false), token);
            _selected = null;
            Rebuild();
            Status = $"已恢复 {result.DisplayName}。";
        }

        private async Task CreateTeamAsync(CancellationToken token)
        {
            var result = await ChangeAsync(new CreateFileTeam(NewName), token);
            Navigate(FileList.Team, result.AffectedId);
            _organizing = true;
            Rebuild();
            Status = $"已创建团队 {result.DisplayName}。";
        }

        private async Task CreateFolderAsync(CancellationToken token)
        {
            var result = await ChangeAsync(new CreateRemoteFileFolder(_team, _folder, NewName), token);
            Navigate(_list, _team, result.AffectedId);
            Status = $"已创建文件夹 {result.DisplayName}。";
        }

        private async Task DeleteFolderAsync(CancellationToken token)
        {
            if (CurrentFolder is not { } folder) return;
            await ChangeAsync(new DeleteRemoteFileFolder(folder.Id), token);
            Navigate(_list, _team, folder.ParentId);
            Status = "已删除空文件夹。";
        }

        private async Task ChangeMemberAsync(bool include, CancellationToken token)
        {
            if (CurrentTeam is not { } team) return;
            if (!Guid.TryParse(Subject.Trim(), out var id) || id == Guid.Empty) throw new InvalidOperationException("请输入有效的成员 ID。");
            await ChangeAsync(new SetFileTeamMember(team.Id, id, include), token);
            Subject = "";
            Status = include ? "已添加团队成员。文档共享权限单独管理。" : "已移除团队成员。";
        }

        private async Task SetShareAsync(RemoteDocumentRole? role, CancellationToken token)
        {
            if (_selected is not { } file || _documents is not { } documents) return;
            if (!Guid.TryParse(Subject.Trim(), out var id) || id == Guid.Empty) throw new InvalidOperationException("请输入有效的共享主体 ID。");
            if (role is { } granted) await documents.ShareAsync(file.DocumentId, new(id, granted), token);
            else await documents.RevokeAsync(file.DocumentId, id, token);
            Subject = "";
            Status = role.HasValue ? "已更新文档共享权限。" : "已撤销该主体的文档权限。";
        }

        private async Task ExportAsync(CancellationToken token)
        {
            if (_selected is not { } file || _documents is not { } client || Window.GetWindow(_owner) is not { } window) return;
            var dialog = new SaveFileDialog { Title = "导出文档归档", Filter = "ZIP 归档|*.zip", DefaultExt = ".zip", FileName = "works-document.zip" };
            if (dialog.ShowDialog(window) != true) return;
            string target = dialog.FileName;
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65_536, true))
                {
                    using var bounded = new DownloadLimit(output, 110L * 1024 * 1024);
                    await client.ExportPortabilityAsync(new([file.DocumentId]), bounded, token);
                    output.Position = 0;
                    _ = await WorksDocumentClient.ReadPortabilityManifestAsync(output, token);
                    await output.FlushAsync(token);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temporary, target, overwrite: true);
                Status = "已保存包含导出清单的文档归档。";
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private async Task UploadAsync(CancellationToken token)
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var dialog = new OpenFileDialog
            {
                Title = "上传文档到文件空间",
                Filter = $"办公文档|*.docx;{WorkbookPackageFormat.OpenWorkbookPatterns};{WorkspaceModel.PresentationPatterns};*.pdf;*.jwork|所有文件|*.*"
            };
            if (dialog.ShowDialog(window) != true) return;
            await StartUploadAsync(dialog.FileName, token);
        }

        private async Task OpenSnapshotAsync(CancellationToken token)
        {
            if (_selected is not { TrashedAt: null } file || Window.GetWindow(_owner) is not WorksWindow window) return;
            var client = _documents ?? throw NotConnected();
            var document = await client.GetAsync(file.DocumentId, token);
            var version = document.CurrentVersion;
            ValidateEditorDownload(version);

            using var content = new MemoryStream((int)version.Bytes);
            await DownloadVerifiedAsync(client, file.DocumentId, version, content, token);
            if (!ReferenceEquals(window.Model.CurrentContent, _owner)) return;
            await RecordOpenedAsync(file.DocumentId, token);
            if (!ReferenceEquals(window.Model.CurrentContent, _owner)) return;
            await window.Model.OpenOrganizationSnapshotAsync(content, document, _http?.BaseAddress, token);
            Status = "已打开组织文件的只读快照。";
        }

        private static void ValidateEditorDownload(RemoteDocumentVersion version)
        {
            if (version.Bytes is < 1 or > DocumentStore.MaximumFileBytes || version.Sha256 is not { Length: 64 })
                throw new InvalidDataException("文件无法在编辑器中打开。请检查版本记录或使用「下载副本」。");
        }

        private async Task RecordOpenedAsync(Guid id, CancellationToken token)
        {
            try { await ChangeAsync(new MarkRemoteFileOpened(id), token); }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "FILE_SPACE_REVISION_CONFLICT")
            {
                await RefreshAsync(token);
                if (_snapshot?.Files.Any(value => value.DocumentId == id && value.TrashedAt is null) == true)
                    await ChangeAsync(new MarkRemoteFileOpened(id), token);
            }
        }

        private async Task FetchCopyAsync(bool openInEditor, CancellationToken token)
        {
            if (_selected is not { TrashedAt: null } file) return;
            var client = _documents ?? throw NotConnected();
            var version = (await client.GetAsync(file.DocumentId, token)).CurrentVersion;
            string extension = DocumentStore.Extension(version.Format);
            string name = SafeCopyName(file.Name, extension);
            string path;
            if (openInEditor)
            {
                ValidateEditorDownload(version);
                var directory = Path.Combine(_copyDirectory, $"{file.DocumentId:N}-{version.Revision}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(directory);
                path = Path.Combine(directory, name);
            }
            else
            {
                if (Window.GetWindow(_owner) is not { } window) return;
                var dialog = new SaveFileDialog { Title = "保存服务文件副本", FileName = name,
                    DefaultExt = extension, Filter = $"文档副本|*{extension}" };
                if (dialog.ShowDialog(window) != true) return;
                path = dialog.FileName;
            }
            if (openInEditor)
            {
                await VerifiedCopyAsync(client, file.DocumentId, version, path, token);
                await RecordOpenedAsync(file.DocumentId, token);
                await _openCopy(path, new(FileOriginKind.OrganizationCopy, file.Name, _http?.BaseAddress?.Authority, version.Revision));
                Status = "已打开可独立编辑的本地副本。";
            }
            else
            {
                var result = await client.DownloadFileAsync(file.DocumentId, path, version.Revision,
                    overwrite: true, TransferProgress(), token);
                Status = result.ReusedBytes > 0 ? "已续传、校验并保存文档副本。" : "已校验并保存文档副本。";
            }
        }

        private WorksCommand Command(Func<CancellationToken, Task> action, Func<bool> enabled) => new(() => _ = RunAsync(action), () => _operation is null && enabled());

        private async Task RunAsync(Func<CancellationToken, Task> action, bool useTimeout = true)
        {
            if (_operation is not null || _lifetime.IsCancellationRequested) return;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            if (useTimeout) source.CancelAfter(OperationTimeout);
            _operation = source;
            Notify(nameof(BusyVisible));
            Requery();
            try { await action(source.Token); }
            catch (WorksSdkException error)
            {
                if (_deviceSession is not null && error.Diagnostic.Code is "SESSION_EXPIRED" or "AUTH_REQUIRED") DisconnectNow();
                Status = error.Diagnostic.Message;
            }
            catch (OperationCanceledException)
            {
                if (!_lifetime.IsCancellationRequested)
                    Status = _showOffline ? "离线文件操作已暂停，本机修改仍已保留。" : _uploading ? "上传已暂停，可在待上传列表继续。" :
                        _transferProgress is { CompletedBytes: > 0 } ? "下载已暂停。重新下载到相同位置或同步离线文件可继续。" : "操作已取消或超时。";
            }
            catch (Exception error) when ((_uploading || _transferProgress is { CompletedBytes: > 0 }) && error is IOException or HttpRequestException)
            {
                Status = _showOffline ? "离线同步中断。重新连接后可继续。" : _uploading ? "上传中断。检查网络和原文件后，可在待上传列表继续。" :
                    "下载中断。检查网络和磁盘空间后可继续下载。";
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or HttpRequestException)
            { Status = error is InvalidDataException or InvalidOperationException ? error.Message : "文件空间操作未完成，请检查连接、地址和本地权限。"; }
            finally
            {
                _operation = null;
                FinishTransfer();
                Notify(nameof(BusyVisible));
                Requery();
            }
        }

        private void Requery()
        {
            OrganizationLogin.Requery();
            Devices.Requery();
            BackToFiles.Requery();
            ShowSearch.Requery();
            foreach (var action in new[] { Connect, Disconnect, Cancel, Refresh, Upload, OpenSnapshot, OpenLocal, Download, History, Favorite, Rename, Trash, Restore, ChooseMove, Move,
                Parent, Organize, CreateTeam, CreateFolder, RenameFolder, DeleteFolder, AddMember, RemoveMember, Export, ShareRead, ShareEdit, Revoke,
                ManageLinks, ManageFolderLinks, DelegateDocumentLinks, DelegateFolderLinks, ReceivedDelegations, OpenLink,
                ToggleOffline, SaveOffline, SyncOffline }) action.Requery();
            Inbox.Requery();
            Administration.Requery();
            ReviewTasks.Requery();
            Approvals.Requery();
            foreach (var item in Lists) item.Open.Requery();
            foreach (var item in Rows) item.Open.Requery();
            foreach (var item in Destinations) item.Open.Requery();
            foreach (var item in OfflineRows) { item.Open.Requery(); item.Edit.Requery(); item.Remove.Requery(); }
            foreach (var item in UploadRows) { item.Continue.Requery(); item.Discard.Requery(); }
        }

        public void Dispose()
        {
            if (_deviceSession is { } device) _ = device.DisposeAsync();
            _deviceSession = null;
            _http?.Dispose();
        }

        private static string Role(RemoteDocumentRole role) => role switch { RemoteDocumentRole.Owner => "所有者", RemoteDocumentRole.Editor => "可编辑", _ => "可读" };
        private static string Glyph(DocumentKind kind) => kind switch { DocumentKind.Workbook => "\uE80A", DocumentKind.Presentation => "\uE7F8", DocumentKind.Pdf => "\uEA90", _ => "\uE8A5" };
        private static string Bytes(long value) => value >= 1024 * 1024 ? $"{value / 1048576d:0.0} MB" : $"{Math.Max(1, value / 1024d):0} KB";
        private static string SafeCopyName(string value, string extension)
        {
            var invalid = Path.GetInvalidFileNameChars();
            string stem = new(Path.GetFileNameWithoutExtension(value).Where(character => !invalid.Contains(character)).ToArray());
            stem = stem.Trim().TrimEnd('.');
            string first = stem.Split('.')[0].ToUpperInvariant();
            if (stem.Length == 0 || first is "CON" or "PRN" or "AUX" or "NUL" ||
                first.Length == 4 && (first.StartsWith("COM", StringComparison.Ordinal) || first.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(first[3]))
                stem = "文档副本";
            return stem + extension;
        }
        private static InvalidOperationException NotConnected() => new("请先连接文件空间。");
    }

    private sealed class TemporaryCredential : IWorksServiceCredentialStore
    {
        private string? _bearer;
        public ValueTask<string?> ReadAsync(string target, CancellationToken cancellationToken = default) => ValueTask.FromResult(_bearer);
        public ValueTask WriteAsync(string target, string bearerToken, CancellationToken cancellationToken = default) { _bearer = bearerToken; return ValueTask.CompletedTask; }
        public ValueTask DeleteAsync(string target, CancellationToken cancellationToken = default) { _bearer = null; return ValueTask.CompletedTask; }
    }

    private static async Task VerifiedCopyAsync(WorksDocumentClient client, Guid id, RemoteDocumentVersion version, string path, CancellationToken token)
    {
        if (version.Bytes is < 0 or > 512L * 1024 * 1024 || version.Sha256 is not { Length: 64 }) throw new InvalidDataException("服务文件大小或摘要无效。");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65_536, true))
            {
                await DownloadVerifiedAsync(client, id, version, file, token);
                await file.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task DownloadVerifiedAsync(WorksDocumentClient client, Guid id, RemoteDocumentVersion version, Stream stream,
        CancellationToken token)
    {
        using var output = new DownloadLimit(stream, version.Bytes);
        await client.DownloadAsync(id, output, version.Revision, token);
        if (stream.Length != version.Bytes) throw new InvalidDataException("下载的文档大小与版本记录不同。");
        stream.Position = 0;
        var checksum = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
        if (!string.Equals(checksum, version.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载的文档摘要与版本记录不同。");
        stream.Position = 0;
    }

    private sealed class DownloadLimit(Stream output, long limit) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => output.Length;
        public override long Position { get => output.Position; set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            output.Write(buffer, offset, count);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            return output.WriteAsync(buffer, cancellationToken);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        private void Check(int count) { if (count > limit - output.Position) throw new InvalidDataException("下载内容超过文档版本的大小。"); }
    }
}
