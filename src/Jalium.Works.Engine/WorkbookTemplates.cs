namespace Jalium.Works.Engine;

public static partial class DocumentStore
{
    internal static DocumentSession CreateWorkbookFromTemplate(DocumentSession template)
    {
        var capture = template.Capture();
        if (capture.Source is not { Format: var format } || !format.IsWorkbookTemplate() ||
            capture.Snapshot.Document is not WorkbookDocument workbook)
            throw new NotSupportedException("请选择 Excel 模板（XLTX、XLTM 或 XLT）。");

        string? title = capture.Path is { } path ? Path.GetFileNameWithoutExtension(path) : template.DisplayName;
        return new DocumentSession(workbook with { Id = Guid.NewGuid() }, notices: template.Notices,
            displayName: title is null ? null : title + " 副本", protection: capture.Protection);
    }
}
