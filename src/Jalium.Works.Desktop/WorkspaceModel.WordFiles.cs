using Jalium.Works.Engine;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private static readonly (DocumentFormat Format, string Label)[] WordDestinations =
    [
        (DocumentFormat.Docx, "Word 文档"),
        (DocumentFormat.Docm, "启用宏的 Word 文档"),
        (DocumentFormat.Dotx, "Word 模板"),
        (DocumentFormat.Dotm, "启用宏的 Word 模板"),
        (DocumentFormat.Works, "Works 文件"),
        (DocumentFormat.Text, "纯文本")
    ];

    private static DocumentFormat PreferredWordSaveFormat(DocumentFormat? source, TextDocument text) =>
        source is { } format && format.IsWordPackage() ? format : text.VbaProject is null ? DocumentFormat.Docx : DocumentFormat.Docm;
}
