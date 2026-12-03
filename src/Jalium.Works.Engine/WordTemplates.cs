namespace Jalium.Works.Engine;

public static partial class DocumentStore
{
    internal static DocumentSession CreateWordFromTemplate(DocumentSession template)
    {
        var capture = template.Capture();
        if (capture.Source is not { Format: var format } || !format.IsWordTemplate() ||
            capture.Snapshot.Document is not TextDocument text)
            throw new NotSupportedException("请选择 Word 模板（DOTX、DOTM 或 DOT）。");

        var notices = template.Notices;
        if (text.VbaProject is not null)
            notices = notices.Add(new("DOC-TEMPLATE-VBA", "VBA 项目", CompatibilityImpact.Information,
                "原模板保留 VBA 项目。新文档继承正文、样式与页面设置。"));
        string? title = capture.Path is { } path ? Path.GetFileNameWithoutExtension(path) : template.DisplayName;
        return new DocumentSession(text with { Id = Guid.NewGuid(), VbaProject = null }, notices: notices,
            displayName: title is null ? null : title + " 副本", protection: capture.Protection);
    }
}
