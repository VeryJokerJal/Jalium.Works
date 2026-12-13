using System.Diagnostics;
using Jalium.UI;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

internal sealed partial class RemoteFilesWorkspace
{
    private WorksDevicePanel? _devices;

    private void AttachDevices(WorksDevicePanel? panel)
    {
        if (_devices is not null)
        {
            _devices.Requested -= DeviceRequested;
            _devices.Snapshot = null;
        }
        _devices = panel;
        if (panel is null) return;
        panel.Snapshot = _view.DeviceDirectory;
        panel.Requested += DeviceRequested;
    }

    private void DeviceRequested(object? sender, WorksDeviceRequestEventArgs args)
    {
        if (!_disposed && ReferenceEquals(sender, _devices)) _view.HandleDeviceRequest(args);
    }

    private sealed partial class View
    {
        private WorksDeviceSession? _deviceSession;
        private string _deviceName = OperatingSystem.IsWindows() ? "Windows 电脑" :
            OperatingSystem.IsLinux() ? "Linux 电脑" : "我的电脑";

        public string DeviceName { get => _deviceName; set => Set(ref _deviceName, value ?? ""); }
        public WorksCommand Devices { get; }
        public WorksCommand OrganizationLogin { get; }
        public WorksCommand BackToFiles { get; }

        private Uri ServiceAddress()
        {
            if (Uri.TryCreate(Endpoint.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var address) &&
                WorksServiceCredentials.IsServiceAddress(address) && address.UserInfo.Length == 0 &&
                address.Query.Length == 0 && address.Fragment.Length == 0) return address;
            throw new InvalidOperationException("请输入有效的 HTTPS 服务地址。本机服务也可使用环回 HTTP 地址。");
        }

        private async Task ConnectOrganizationAsync(CancellationToken token)
        {
            _owner.TakePassword();
            var address = ServiceAddress();
            Status = "请在系统浏览器中完成组织登录。";
            try
            {
                var session = await WorksDeviceSession.SignInWithOrganizationAsync(address, DeviceName.Trim(), OpenBrowser, token);
                await ConnectAccountAsync(session, session.Credentials, null, token);
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException or NotSupportedException)
            {
                Status = "无法打开浏览器或接收本机登录回调。请检查默认浏览器和本机网络。";
            }

            static Task OpenBrowser(Uri address, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                using var process = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
                return Task.CompletedTask;
            }
        }

        private async Task ConnectAccountAsync(WorksDeviceSession? session, WorksServiceCredentials credentials,
            Func<CancellationToken, ValueTask>? remember, CancellationToken token)
        {
            var candidate = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                { BaseAddress = credentials.ServiceAddress, Timeout = TimeSpan.FromSeconds(35) };
            try
            {
                var files = new WorksFileSpaceClient(candidate, credentials);
                var snapshot = await files.GetAsync(token);
                if (session is not null && (session.TenantId != snapshot.TenantId || session.SubjectId != snapshot.SubjectId))
                    throw new InvalidDataException("登录账户和文件空间不一致，请重新连接。");
                if (remember is not null) await remember(token);
                token.ThrowIfCancellationRequested();
                _deviceSession = session;
                _http = candidate;
                _shareCredentials = credentials;
                _files = files;
                _documents = new(candidate, credentials);
                ApplySnapshot(snapshot);
                await LoadUploadQueueAsync(token);
                Status = session is null ? "已连接旧版服务，当前服务不支持设备注销。" : "已连接文件空间。";
            }
            finally
            {
                if (!ReferenceEquals(candidate, _http))
                {
                    candidate.Dispose();
                    if (session is not null) await session.DisposeAsync();
                }
            }
        }

        private async Task DisconnectAsync(CancellationToken token)
        {
            if (_deviceSession is not { } device) { DisconnectNow(); return; }
            try
            {
                await device.SignOutAsync(token);
                DisconnectNow();
                Status = "已注销本机。离线文件已保留。";
            }
            catch (Exception error) when (error is HttpRequestException or WorksSdkException or OperationCanceledException or IOException)
            {
                DisconnectNow();
                Status = "本机已断开。未能确认服务端注销，请在其他设备上核对。";
            }
        }

        public Visibility DevicesVisible => UiState.Visible(DeviceDirectory is not null);
        public Visibility WorkspaceVisible => UiState.Visible(DeviceDirectory is null);
        internal RemoteDeviceDirectory? DeviceDirectory { get; private set; }

        private void ShowDirectory(RemoteDeviceDirectory? directory)
        {
            DeviceDirectory = directory;
            if (_owner._devices is { } panel) panel.Snapshot = directory;
            Notify(nameof(DevicesVisible));
            Notify(nameof(WorkspaceVisible));
            Notify(nameof(BrowserVisible));
            Devices.Requery();
            BackToFiles.Requery();
            BindSearch();
        }

        private async Task OpenDevicesAsync(CancellationToken token)
        {
            if (_owner._devices is null)
                throw new InvalidOperationException("当前模板缺少登录设备面板。");
            await LoadDevicesAsync(token);
        }

        private async Task LoadDevicesAsync(CancellationToken token)
        {
            if (_documents is not { } client || _snapshot is not { } account) throw NotConnected();
            var next = await client.GetDevicesAsync(token);
            token.ThrowIfCancellationRequested();
            if (next.SubjectId != account.SubjectId || next.TenantId != account.TenantId ||
                next.Devices.IsDefault || next.Devices.Length > 12 ||
                next.Devices.Any(d => d is null || d.Id == Guid.Empty || string.IsNullOrWhiteSpace(d.Name)) ||
                next.Devices.DistinctBy(d => d.Id).Count() != next.Devices.Length ||
                _deviceSession is { } session && session.DeviceId != next.CurrentId ||
                next.CurrentId is { } current && !next.Devices.Any(d => d.Id == current))
                throw new InvalidDataException("设备列表与登录账户不一致，请重新连接。");
            ShowDirectory(next);
        }

        internal void HandleDeviceRequest(WorksDeviceRequestEventArgs request)
        {
            if (_operation is not null || _documents is null || DeviceDirectory is null)
            {
                _owner._devices?.ReportFailure("请稍后刷新设备列表。");
                return;
            }
            _ = RunAsync(async token =>
            {
                bool completed = false;
                try
                {
                    if (request.Action == WorksDeviceAction.Revoke && request.DeviceId is { } id)
                    {
                        if (id == DeviceDirectory?.CurrentId)
                        {
                            await DisconnectAsync(token);
                            return;
                        }
                        await _documents.RevokeDeviceAsync(id, token);
                    }
                    if (request.Action == WorksDeviceAction.RevokeOthers)
                        await _documents.RevokeOtherDevicesAsync(token);
                    await LoadDevicesAsync(token);
                    completed = true;
                    Status = request.Action == WorksDeviceAction.Refresh ? "设备列表已刷新。" : "所选设备已注销。";
                }
                finally
                {
                    if (!completed && DeviceDirectory is not null && !_lifetime.IsCancellationRequested)
                        _owner._devices?.ReportFailure("无法确认设备状态。请刷新列表后重试。");
                }
            });
        }
    }
}
