using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Serialization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Desktop;

internal enum FileOriginKind { Organization, OrganizationCopy, History, Offline, Conflict, SharedLink }

internal sealed record WorkspaceFileOrigin(FileOriginKind Kind, string Name, string? Host = null, long? Revision = null)
{
    [JsonIgnore]
    public string Label => Kind switch
    {
        FileOriginKind.Organization => "组织文件空间",
        FileOriginKind.OrganizationCopy => "组织文件副本",
        FileOriginKind.History => "历史版本",
        FileOriginKind.Offline => "离线文件",
        FileOriginKind.Conflict => "冲突副本",
        FileOriginKind.SharedLink => "共享链接",
        _ => "文档来源"
    };
}

internal static class FileSourceLabels
{
    internal static string Format(DocumentFormat format) => DocumentStore.Extension(format)[1..].ToUpperInvariant();

    internal static WorkspaceFileOrigin? Origin(WorkspaceDocument document)
    {
        if (document.SharedStorage is { Draft: var draft })
            return new(FileOriginKind.SharedLink, draft.Name, draft.ServiceAddress.Authority, draft.BaseRevision);
        return document.Origin;
    }

    internal static string OriginLabel(WorkspaceDocument document) => Origin(document)?.Label ??
        (document.Session.IsRecovered ? "恢复副本" : document.Session.Path is not null ? "此设备" :
         document.Session.SourceFormat.HasValue ? "导入副本" : "新建文档");
}

internal sealed partial class WorkspaceModel
{
    internal Task<ContentDialogResult> ShowFileSourceAsync(DocumentTab tab) =>
        _window.ShowContentDialogAsync(FileSourcePane.CreateDialog(tab.Document));
}

public sealed class FileSourcePane : Control
{
    static FileSourcePane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(FileSourcePane),
        new FrameworkPropertyMetadata(typeof(FileSourcePane)));

    internal static ContentDialog CreateDialog(WorkspaceDocument document) => new()
    {
        Title = "文件信息", Content = new FileSourcePane { DataContext = new FileSourceModel(document) },
        CloseButtonText = "完成"
    };
}

internal sealed class FileSourceModel
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FileSourceModel))]
    internal FileSourceModel(WorkspaceDocument document)
    {
        var source = document.Session.SourceInfo;
        var kind = document.Session.Snapshot.Document.Kind;
        var origin = FileSourceLabels.Origin(document);
        Icon = FileAppearance.Icon(kind);
        Tint = FileAppearance.Brush(kind, true);
        Accent = FileAppearance.Brush(kind, false);
        Name = origin?.Name ?? source.FileName ?? document.Title;
        Format = source.Format is { } format ? FileSourceLabels.Format(format) : FileAppearance.KindLabel(kind);
        Origin = FileSourceLabels.OriginLabel(document);
        Access = source.IsReadOnly ? (document.SharedReview is null ? "只读" : "只读 · 可写批注") : "可编辑";
        Revision = origin?.Revision?.ToString(CultureInfo.InvariantCulture) ?? "";
        Host = origin?.Host ?? "";
        Location = source.LocalPath ?? "";
        if (source.ExtensionMismatch && source.Format is { } actual)
        {
            string suffix = Path.GetExtension(source.FileName) ?? "";
            Note = suffix.Length == 0 ? $"文件没有扩展名。实际格式为 {Format}。" :
                $"扩展名 {suffix} 与实际格式 {Format} 不一致。可另存为 {DocumentStore.Extension(actual)} 文件。";
        }
    }

    public string Name { get; }
    public string Icon { get; }
    public Brush Tint { get; }
    public Brush Accent { get; }
    public string Format { get; }
    public string Origin { get; }
    public string Access { get; }
    public string Revision { get; }
    public string Host { get; }
    public string Location { get; }
    public string Note { get; } = "";
    public Visibility RevisionVisibility => WorkspaceModel.Visible(Revision.Length > 0);
    public Visibility HostVisibility => WorkspaceModel.Visible(Host.Length > 0);
    public Visibility LocationVisibility => WorkspaceModel.Visible(Location.Length > 0);
    public Visibility NoteVisibility => WorkspaceModel.Visible(Note.Length > 0);
}
