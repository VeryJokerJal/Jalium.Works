using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    internal override IReadOnlyList<EditorCommand> CreateEditorCommands() =>
    [
        new(this, "pdf.fit-width", "适应宽度", "适宽 缩放 fit width", _tools.FitWidthCommand),
        new(this, "pdf.fit-page", "适合整页", "整页 缩放 fit page", _tools.FitPageCommand),
        new(this, "pdf.next", "下一页", "翻页 next page", _tools.NextCommand),
        new(this, "pdf.previous", "上一页", "翻页 previous page", _tools.PreviousCommand),
        new(this, "pdf.navigation", "书签和命名目的地", "导航 bookmarks", _tools.NavigationCommand),
        new(this, "pdf.organize", "整理页面", "排序 organize pages", _tools.OrganizeCommand),
        new(this, "pdf.annotations", "批注", "标注 annotations comments", _tools.AnnotationCommand),
        new(this, "pdf.forms", "填写表单", "表单 forms", _tools.FormCommand),
        new(this, "pdf.signatures", "数字签名", "签名 signatures", _tools.SignaturesCommand)
    ];
}
