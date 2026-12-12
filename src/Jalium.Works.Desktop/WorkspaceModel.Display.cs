using Jalium.UI;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private readonly WorksDisplayMonitor _display;
    private bool _showHistory;
    private bool _displayCheckpointPending;
    private WorksDisplayIncident? _lastDisplayIncident;
    public sealed record DisplayHistoryItem(string Time, string Title, string Detail);
    private WorksDisplayProfile DisplayProfile => _group.Display;

    public string DisplayBackend => BackendName(_display.Backend);
    public string DisplayScale => $"界面缩放   {_display.Scale:P0}";
    public string DisplayState => _lastDisplayIncident is { Change: not WorksDisplayChange.Started } incident
        ? Describe(incident) : Program.DisplayStart switch
        {
            DisplayLaunch.SoftwareOnce => "上次显示中断，本次使用软件绘制。",
            DisplayLaunch.Environment => "本次启动使用外部指定的绘制方式。",
            _ => "绘制设备由 Jalium 管理，切换设备时保留编辑会话。"
        };
    public string DisplayChoice => DisplayProfile.SoftwareOnce ? "取消单次回退" :
        DisplayProfile.PreferSoftware ? "恢复自动选择" : "改用软件绘制";
    public string DisplayNext => DisplayProfile.SoftwareOnce ? "下次启动 · 仅使用一次软件绘制" :
        DisplayProfile.PreferSoftware ? "下次启动 · 软件绘制" : "下次启动 · 自动选择";
    public string DisplayHistoryLabel => _showHistory ? "收起记录" : $"显示记录   {DisplayProfile.History.Length}";
    public Visibility DisplayHistoryPanel => Visible(_showHistory);
    public Visibility DisplayHistoryEmpty => Visible(DisplayProfile.History.IsEmpty);
    public Visibility ClearHistoryPanel => Visible(!DisplayProfile.History.IsEmpty);
    internal WorksDisplayIncident? LastDisplayIncident => _lastDisplayIncident;
    public IReadOnlyList<DisplayHistoryItem> DisplayHistory => _showHistory
        ? [.. DisplayProfile.History.Select(entry => new DisplayHistoryItem(entry.Time.ToLocalTime().ToString("MM-dd HH:mm:ss"),
            Describe(entry), $"{BackendName(entry.Before)}  →  {BackendName(entry.After)}     ·     {entry.Scale:P0}"))] : [];

    public WorksCommand DisplaySettingsCommand => new(() =>
    {
        Navigate(WorkspacePage.Settings);
        _ = _window.Dispatcher.BeginInvoke(_preferences.FocusDisplay);
    });
    public WorksCommand RefreshDisplayCommand => new(_display.Refresh);
    public WorksCommand ToggleSoftwareCommand => new(() => _ = Run(async () =>
    {
        await _group.UpdateDisplayAsync(p => p.WithSoftware(!p.PreferSoftware && !p.SoftwareOnce));
        Inform(Program.DisplayStart == DisplayLaunch.Environment
            ? "已保存。外部指定的绘制方式优先于此设置。" : "显示偏好已保存，重新启动 Jalium Works 后生效。");
    }));
    public WorksCommand ToggleDisplayHistoryCommand => new(() =>
    {
        _showHistory = !_showHistory;
        DisplaySettingsChanged();
    });
    public WorksCommand ClearDisplayHistoryCommand => new(() =>
        _ = Run(() => _group.UpdateDisplayAsync(p => p with { History = [] })));

    private void DisplayChanged(WorksDisplayIncident change)
    {
        _lastDisplayIncident = change;
        Notify(nameof(DisplayBackend));
        Notify(nameof(DisplayScale));
        Notify(nameof(DisplayState));
        if (change.Change == WorksDisplayChange.Started && !DisplayProfile.SoftwareOnce) return;

        System.Diagnostics.Trace.TraceInformation($"Display {change.Change} {change.Before} -> {change.After} " +
            $"DPI={change.Scale:F2} deviceLost={change.DeviceLossReported}");
        if (change.Change != WorksDisplayChange.Unavailable && change.Change != WorksDisplayChange.Started)
        {
            // Rebuild retained drawing commands, including those on background tabs. Leave editor
            // instances, selections, IME compositions and all CPU document data in place.
            foreach (var tab in Tabs) tab.Frame.RefreshTransferredVisuals();
        }
        if (change.NeedsCheckpoint && _initialized && !_closing && Preferences.RecoveryEnabled)
            _ = Run(CheckpointDisplayAsync);
        if (change.Change is WorksDisplayChange.SoftwareFallback or WorksDisplayChange.Unavailable
            or WorksDisplayChange.Restored or WorksDisplayChange.DeviceRecovered)
            Inform(Describe(change));
        _ = Run(() => _group.UpdateDisplayAsync(profile => profile.Record(change, Program.DisplayStart)));
    }

    internal async Task CheckpointDisplayAsync()
    {
        if (_displayCheckpointPending || _group.IsChangingWindows || _lifetime.IsCancellationRequested) return;
        _displayCheckpointPending = true;
        try
        {
            // A device reset may affect several windows together. Unlike a periodic tick this request
            // waits its turn and rechecks tab ownership after taking the shared writer gate.
            await WriteRecoveryAsync(waitForWriter: true);
            if (!_closing && !_lifetime.IsCancellationRequested) await _group.PersistAsync(onlyViewChanges: true);
        }
        finally { _displayCheckpointPending = false; }
    }

    internal void DisplaySettingsChanged()
    {
        Notify(nameof(DisplayHistory));
        Notify(nameof(DisplayHistoryLabel));
        Notify(nameof(DisplayHistoryPanel));
        Notify(nameof(DisplayHistoryEmpty));
        Notify(nameof(ClearHistoryPanel));
        Notify(nameof(DisplayChoice));
        Notify(nameof(DisplayNext));
    }

    private static string BackendName(WorksDisplayBackend backend) => backend switch
    {
        WorksDisplayBackend.Direct3D12 => "Direct3D 12",
        WorksDisplayBackend.Vulkan => "Vulkan",
        WorksDisplayBackend.Metal => "Metal",
        WorksDisplayBackend.Software => "软件绘制",
        WorksDisplayBackend.Unavailable => "等待显示设备",
        _ => "系统绘制"
    };

    private static string Describe(WorksDisplayIncident entry) => entry.Change switch
    {
        WorksDisplayChange.Unavailable => "显示设备暂不可用，正在等待恢复。",
        WorksDisplayChange.SoftwareFallback when entry.DeviceLossReported => "绘制设备连接中断，已切换到软件绘制。",
        WorksDisplayChange.SoftwareFallback => $"{BackendName(entry.Before)} 绘制目标已更换，当前使用软件绘制。",
        WorksDisplayChange.Restored => "显示设备已恢复，工作区已请求重新绘制。",
        WorksDisplayChange.DeviceRecovered => "绘制设备连接中断，Jalium 已重建显示资源。",
        WorksDisplayChange.TargetRecreated => "原绘制目标已更换，工作区已请求重新绘制。",
        WorksDisplayChange.BackendChanged => "绘制方式已切换，工作区已请求重新绘制。",
        WorksDisplayChange.ScaleChanged => $"显示缩放从 {entry.OldScale:P0} 调整为 {entry.Scale:P0}。",
        WorksDisplayChange.ManualRefresh => "已按要求重新布局和绘制当前窗口。",
        _ => "绘制设备已就绪。"
    };
}
