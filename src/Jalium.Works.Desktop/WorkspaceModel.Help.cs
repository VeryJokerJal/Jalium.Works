using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private async Task ShowHelpAsync()
    {
        if (_window.IsClosingWorkspace || !_window.WorkspaceView.IsEnabled) return;
        var tab = ActiveTab;
        await using var session = tab is null ? null : new WorksSession(tab.Session, ownsSession: false);
        var view = new HelpView(tab?.ViewTitle, session?.GetCapabilities() ?? []);
        bool canReview = tab is { NoticeVisibility: Visibility.Visible, Busy: false };
        var dialog = new ContentDialog
        {
            Title = "帮助与兼容性",
            Content = new WorkspaceHelpPane { DataContext = view },
            PrimaryButtonText = "搜索命令",
            SecondaryButtonText = canReview ? "查看兼容报告" : "",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        switch (await _window.ShowContentDialogAsync(dialog))
        {
            case ContentDialogResult.Primary:
                CommandSearch.Open.Execute(null);
                break;
            case ContentDialogResult.Secondary when ReferenceEquals(ActiveTab, tab) && tab is { CompatibilityIsOpen: false }:
                tab.NoticesCommand.Execute(null);
                break;
        }
    }

    private async Task<bool> ConfirmCompatibilitySaveAsync(DocumentTab tab, SavePreflight preflight, string name, bool replacing)
    {
        var report = WorksCompatibility.Review(tab.Session.Snapshot, preflight.Notices);
        CompatibilityTarget? location = null;
        var dialog = new ContentDialog
        {
            Title = replacing ? "替换前检查兼容性" : "保存前检查兼容性",
            PrimaryButtonText = replacing ? "替换并保存" : preflight.IsOriginal ? "保存" : "保存副本",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        var view = new SaveCompatibilityView(name, preflight.Format, report, target =>
        {
            location = target;
            dialog.Hide();
        });
        dialog.Content = new SaveCompatibilityPane { DataContext = view };
        var answer = await _window.ShowContentDialogAsync(dialog);
        if (location is not null && ReferenceEquals(ActiveTab, tab) && !_window.IsClosingWorkspace &&
            tab.Session.Snapshot.Revision == preflight.Revision)
        {
            if (!tab.Editor.LocateCompatibilityTarget(location)) Inform("当前位置无法定位。请重新检查文档。");
        }
        return location is null && answer == ContentDialogResult.Primary;
    }
}

public sealed class WorkspaceHelpPane : Control
{
    static WorkspaceHelpPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkspaceHelpPane),
        new FrameworkPropertyMetadata(typeof(WorkspaceHelpPane)));
}

public sealed class SaveCompatibilityPane : Control
{
    static SaveCompatibilityPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SaveCompatibilityPane),
        new FrameworkPropertyMetadata(typeof(SaveCompatibilityPane)));
}

internal sealed class HelpView
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(HelpView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CapabilityRow))]
    internal HelpView(string? title, ImmutableArray<WorksCapability> capabilities)
    {
        Title = title ?? "";
        Capabilities = capabilities.Select(item => new CapabilityRow(Operation(item.Operation), Support(item.Support), item.Scope)).ToArray();
    }

    public string Title { get; }
    public CapabilityRow[] Capabilities { get; }
    public Visibility CapabilitiesVisibility => UiState.Visible(Capabilities.Length > 0);

    private static string Operation(WorksOperation operation) => operation switch
    {
        WorksOperation.Read => "读取", WorksOperation.Render => "显示", WorksOperation.Edit => "编辑",
        WorksOperation.Calculate => "计算", WorksOperation.Execute => "执行", WorksOperation.Export => "导出",
        WorksOperation.RoundTrip => "往返保存", _ => ""
    };

    private static string Support(WorksSupport support) => support switch
    {
        WorksSupport.Limited => "有限支持", WorksSupport.ViewOnly => "只读", WorksSupport.Preserved => "保留源内容",
        _ => "未支持"
    };

    internal sealed record CapabilityRow(string Operation, string Support, string Scope);
}

internal sealed class SaveCompatibilityView
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SaveCompatibilityView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Issue))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CompatibilityReviewView.LocationRow))]
    internal SaveCompatibilityView(string fileName, DocumentFormat? format, WorksCompatibilityReport report, Action<CompatibilityTarget> locate)
    {
        FileName = fileName;
        Format = format is { } type ? FileSourceLabels.Format(type) : "";
        Items = [.. report.Items.OrderByDescending(item => item.Notice.Impact).Select(item => new Issue(
            CompatibilityReviewView.Label(item.Notice), CompatibilityReviewView.ImpactLabel(item.Notice.Impact),
            item.Notice.Message, [.. item.Locations.Where(location => location.CanLocate).Select(location =>
                new CompatibilityReviewView.LocationRow(location.Label, new(() => locate(location.Target))))]))];
    }

    public string FileName { get; }
    public string Format { get; }
    public Issue[] Items { get; }
    internal sealed record Issue(string Title, string Severity, string Message, CompatibilityReviewView.LocationRow[] Locations);
}
