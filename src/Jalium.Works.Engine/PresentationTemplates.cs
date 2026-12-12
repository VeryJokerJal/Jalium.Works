namespace Jalium.Works.Engine;

public static partial class DocumentStore
{
    internal static DocumentSession CreatePresentationFromTemplate(DocumentSession template)
    {
        var capture = template.Capture();
        if (capture.Source is not { Format: var format } || !format.IsPresentationTemplate() ||
            capture.Snapshot.Document is not PresentationDocument presentation)
            throw new NotSupportedException("请从原生 PowerPoint 模板（POTX 或 POTM）创建文稿。");

        if (presentation.IsEditRestricted)
            throw new UnauthorizedAccessException("此模板已限制编辑，不能用于创建可编辑文稿。");
        var notices = template.Notices;
        if (presentation.VbaProject is not null)
            notices = notices.Add(new("PPT-TEMPLATE-VBA", "VBA 项目", CompatibilityImpact.Information,
                "新文稿继承幻灯片、版式和主题。VBA 项目随原模板保留。"));
        string? title = capture.Path is { } path ? Path.GetFileNameWithoutExtension(path) : template.DisplayName;
        return new DocumentSession(presentation with { Id = Guid.NewGuid(), VbaProject = null }, notices: notices,
            displayName: title is null ? null : title + " 副本", protection: capture.Protection);
    }
}
