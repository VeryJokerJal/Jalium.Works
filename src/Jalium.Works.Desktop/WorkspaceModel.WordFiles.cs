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
        (DocumentFormat.Odt, "OpenDocument 文字文档"),
        (DocumentFormat.Rtf, "富文本格式"),
        (DocumentFormat.Html, "HTML 网页"),
        (DocumentFormat.Works, "Works 文件"),
        (DocumentFormat.Text, "纯文本")
    ];

    private static readonly string WordFilePatterns = WordPackageFormat.OpenFilePatterns + ";*.doc;*.dot;*.odt;*.rtf;*.html;*.htm;*.txt";

    private static DocumentFormat PreferredWordSaveFormat(DocumentFormat? source, TextDocument text) =>
        source is { } format && (format.IsWordPackage() || format is DocumentFormat.Odt or DocumentFormat.Rtf or DocumentFormat.Html)
            ? format : source == DocumentFormat.Dot ? DocumentFormat.Dotx :
            text.VbaProject is null ? DocumentFormat.Docx : DocumentFormat.Docm;
}
