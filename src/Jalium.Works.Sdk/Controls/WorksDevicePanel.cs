using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Sdk.UI;

public enum WorksDeviceAction { Refresh, Revoke, RevokeOthers }

public sealed class WorksDeviceRequestEventArgs(WorksDeviceAction action, Guid? deviceId) : EventArgs
{
    public WorksDeviceAction Action { get; } = action;
    public Guid? DeviceId { get; } = deviceId;
}

/// <summary>Lookless view of a device directory. The host handles confirmed requests and supplies the next snapshot.</summary>
[TemplatePart(Name = "PART_DeviceSurface", Type = typeof(FrameworkElement))]
public sealed class WorksDevicePanel : Control
{
    private readonly PanelState _state;
    private FrameworkElement? _surface;

    static WorksDevicePanel() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksDevicePanel),
        new FrameworkPropertyMetadata(typeof(WorksDevicePanel)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PanelState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DeviceRow))]
    [DynamicDependency(nameof(Snapshot), typeof(WorksDevicePanel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkButton))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkItemsControl))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkGlyph))]
    public WorksDevicePanel() => _state = new(this);

    public static readonly DependencyProperty SnapshotProperty = DependencyProperty.Register(nameof(Snapshot),
        typeof(RemoteDeviceDirectory), typeof(WorksDevicePanel),
        new PropertyMetadata(null, static (owner, _) => ((WorksDevicePanel)owner)._state.Load()));

    public RemoteDeviceDirectory? Snapshot
    {
        get => (RemoteDeviceDirectory?)GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    public event EventHandler<WorksDeviceRequestEventArgs>? Requested;
    public void ReportFailure(string reason) => _state.Fail(reason);

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_DeviceSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = _state;
    }

    private sealed record DeviceRow(string Name, string Method, string Date, string Details,
        string AccessibleName, WorksCommand Revoke);

    private sealed class PanelState : Bindable
    {
        private readonly WorksDevicePanel _owner;
        private bool _busy, _failed;
        private WorksDeviceRequestEventArgs? _pending;
        private RemoteDeviceDirectory? Board => _owner.Snapshot;
        private RemoteDevice? Current => Board?.Devices.FirstOrDefault(d => d.Id == Board.CurrentId);
        private bool Ready => !_busy && !_failed && _pending is null && Board is not null;

        internal PanelState(WorksDevicePanel owner)
        {
            _owner = owner;
            Refresh = new(() => Send(new(WorksDeviceAction.Refresh, null)), () => Board is not null && !_busy && _pending is null);
            Others = new(() => Ask(new(WorksDeviceAction.RevokeOthers, null), "其他所有设备"),
                () => Ready && Current is not null && Rows.Length != 0);
            ThisDevice = new(() => Ask(new(WorksDeviceAction.Revoke, Current!.Id), "本机"), () => Ready && Current is not null);
            Confirm = new(() => Send(_pending!), () => !_busy && _pending is not null);
            Cancel = new(() => { _pending = null; Update(); }, () => !_busy && _pending is not null);
        }

        public WorksCommand Refresh { get; }
        public WorksCommand ThisDevice { get; }
        public WorksCommand Others { get; }
        public WorksCommand Confirm { get; }
        public WorksCommand Cancel { get; }
        public DeviceRow[] Rows { get; private set; } = [];
        public string Message { get; private set; } = "";
        public string Question { get; private set; } = "";
        public string Consequence => _pending?.DeviceId == Current?.Id
            ? "本机将断开文件空间连接。已保存的离线文件会保留。"
            : "所选会话和已打开的共享链接会失效。再次访问需要重新登录。";
        public string Name => Current?.Name ?? "";
        public string Method => Current is { } device ? Authentication(device) : "";
        public string Expires => Current is { } d ? $"有效至 {d.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm}" : "";
        public string Heading => Current is null ? $"登录设备  ·  {Rows.Length}" : $"其他设备  ·  {Rows.Length}";
        public Visibility Here => UiState.Visible(Current is not null);
        public Visibility Bulk => UiState.Visible(Current is not null && Rows.Length > 0);
        public Visibility Empty => UiState.Visible(Rows.Length == 0);
        public Visibility Review => UiState.Visible(_pending is not null);
        public Visibility Notice => UiState.Visible(Message.Length > 0);

        private static string Authentication(RemoteDevice d) => !d.Organization ? "服务令牌" :
            d.MultiFactor ? "组织登录  ·  已通过多因素认证" : "组织登录";

        internal void Load()
        {
            _pending = null;
            _busy = _failed = false;
            Message = "";
            var source = Board;
            Rows = source is null ? [] : source.Devices.Where(d => d.Id != source.CurrentId).Select(d =>
                new DeviceRow(d.Name, Authentication(d), $"最近认证 {d.RefreshedAt.ToLocalTime():MM-dd HH:mm}",
                    $"登录于 {d.SignedInAt.ToLocalTime():yyyy-MM-dd HH:mm}，有效至 {d.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm}",
                    $"注销设备 {d.Name}", new WorksCommand(() =>
                        Ask(new(WorksDeviceAction.Revoke, d.Id), $"“{d.Name}”"),
                        () => Ready && ReferenceEquals(Board, source)))).ToArray();
            foreach (string name in new[] { nameof(Rows), nameof(Name), nameof(Method), nameof(Expires), nameof(Heading),
                nameof(Here), nameof(Bulk), nameof(Empty) }) Notify(name);
            Update();
        }

        private void Ask(WorksDeviceRequestEventArgs request, string label)
        {
            _pending = request;
            Question = $"注销{label}？";
            Update();
        }

        private void Send(WorksDeviceRequestEventArgs request)
        {
            _pending = null;
            _busy = true;
            Message = request.Action == WorksDeviceAction.Refresh ? "正在刷新设备列表…" : "正在注销…";
            Update();
            if (_owner.Requested is { } host) host(_owner, request);
            else Fail("请连接服务后重试。");
        }

        internal void Fail(string reason)
        {
            _busy = false;
            _failed = true;
            _pending = null;
            Message = reason;
            Update();
        }

        private void Update()
        {
            foreach (string name in new[] { nameof(Question), nameof(Consequence), nameof(Review), nameof(Message), nameof(Notice) })
                Notify(name);
            Refresh.Requery();
            Others.Requery();
            ThisDevice.Requery();
            Confirm.Requery();
            Cancel.Requery();
            foreach (var row in Rows) row.Revoke.Requery();
        }
    }
}
