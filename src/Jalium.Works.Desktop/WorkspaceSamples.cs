using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal static class WorkspaceSamples
{
    internal static TextDocument Brief() => WorksSystemTemplates.Brief();
    internal static WorkbookDocument Budget() => WorksSystemTemplates.Budget();
    internal static PresentationDocument Proposal() => WorksSystemTemplates.Proposal();

    internal static TextDocument Checklist() => new(Guid.NewGuid(),
    [
        TextParagraph.Create("发布审阅清单", ParagraphRole.Title),
        TextParagraph.Create("版本与内容", ParagraphRole.Heading),
        TextParagraph.Create("核对版本、日期、负责人和对外发布范围。清理草稿标记与不应对外共享的内容。"),
        TextParagraph.Create("格式与呈现", ParagraphRole.Heading),
        TextParagraph.Create("逐页检查标题、图表和页边距。确认文档可以打印，正文可以搜索和复制。"),
        TextParagraph.Create("通过条件", ParagraphRole.Heading),
        TextParagraph.Create("关键文档均已复核。任何已知格式差异都有记录，原始版本可按需恢复。")
    ], new PageSetup());
}
