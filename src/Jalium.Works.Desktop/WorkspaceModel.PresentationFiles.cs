using Microsoft.Win32;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private static readonly (DocumentFormat Format, string Label)[] PresentationDestinations =
    [
        (DocumentFormat.Pptx, "PowerPoint 演示文稿"),
        (DocumentFormat.Potx, "PowerPoint 模板"),
        (DocumentFormat.Ppsx, "PowerPoint 放映文件"),
        (DocumentFormat.Pptm, "启用宏的 PowerPoint 演示文稿"),
        (DocumentFormat.Potm, "启用宏的 PowerPoint 模板"),
        (DocumentFormat.Ppsm, "启用宏的 PowerPoint 放映文件"),
        (DocumentFormat.Odp, "OpenDocument 演示文稿"),
        (DocumentFormat.Works, "Works 文件")
    ];

    internal static readonly string PresentationPatterns = string.Join(';', PresentationDestinations.Where(option => option.Format != DocumentFormat.Works).Select(option =>
        "*" + DocumentStore.Extension(option.Format))) + ";*.ppt";

    private static string SaveFilter((DocumentFormat Format, string Label) option) =>
        $"{FormatLabel(option)}|*{DocumentStore.Extension(option.Format)}";

    private static string FormatLabel((DocumentFormat Format, string Label) option) =>
        $"{option.Label} (*{DocumentStore.Extension(option.Format)})";

    private static DocumentFormat PreferredPresentationSaveFormat(DocumentFormat? source, PresentationDocument deck) =>
        source is { } format && (format.IsPresentationPackage() || format == DocumentFormat.Odp)
            ? format : deck.VbaProject is null ? DocumentFormat.Pptx : DocumentFormat.Pptm;

    private static int OfficeFilterIndex((DocumentFormat Format, string Label)[] destinations, DocumentFormat format) => Array.FindIndex(destinations,
        option => option.Format == format) + 1;

    private async Task<DocumentFormat?> SelectOfficeSaveFormatAsync((DocumentFormat Format, string Label)[] destinations,
        DocumentFormat initial, string title)
    {
        var picker = new OfficeSaveFormatPicker
        {
            Formats = destinations.Select(FormatLabel).ToArray(),
            SelectedIndex = OfficeFilterIndex(destinations, initial) - 1
        };
        var result = await _window.ShowContentDialogAsync(new ContentDialog
        {
            Title = title, Content = picker, PrimaryButtonText = "选择位置", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        });
        return result == ContentDialogResult.Primary && (uint)picker.SelectedIndex < destinations.Length
            ? destinations[picker.SelectedIndex].Format : null;
    }

    internal async Task<PresentationPublishDestination?> SelectFinalCopyAsync(DocumentTab tab, PresentationPublishRequest request)
    {
        var format = request.SuggestedFormat;
        if (OperatingSystem.IsLinux())
        {
            var formats = PresentationDestinations.Where(option => option.Format is DocumentFormat.Ppsx or DocumentFormat.Ppsm).ToArray();
            if (await SelectOfficeSaveFormatAsync(formats, format, "发布只读放映副本") is not { } choice) return null;
            format = choice;
        }
        if (tab.Workspace != this || tab.Session.Snapshot.Document.Id != request.DocumentId) return null;
        var target = PowerPointEditor.PickFinalCopyDestination(_window, tab.Session.Path, format, singleFormat: OperatingSystem.IsLinux());
        if (target is null) return null;
        var path = Path.GetFullPath(target.Path);
        if (FindOpenTab(path) is not null || _group.PendingPaths.Contains(path))
            throw new IOException("目标文件已打开或正在保存，请选择其他文件名。");
        if (!target.Overwrite && File.Exists(path))
        {
            if (await Prompt("替换文件", $"「{Path.GetFileName(path)}」已存在。", "替换", null, "取消",
                defaultButton: ContentDialogButton.Close) != ContentDialogResult.Primary) return null;
            return new(path, true);
        }
        return target;
    }

    internal void StartInitialSlideShow(string path)
    {
        if (FindOpenTab(Path.GetFullPath(path)) is not { Editor: PowerPointEditor editor } tab ||
            tab.Session.SourceFormat is not (DocumentFormat.Ppsx or DocumentFormat.Ppsm)) return;

        _ = tab.Workspace.Window.Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(tab.Workspace.ActiveTab, tab)) editor.StartSlideShow();
        });
    }

    private async Task NewFromLocalTemplateAsync()
    {
        var picker = new OpenFileDialog
        {
            Title = "从本地模板新建",
            Filter = "Office 模板|*.dotx;*.dotm;*.dot;*.xltx;*.xltm;*.xlt;*.potx;*.potm|Word 模板|*.dotx;*.dotm;*.dot|Excel 模板|*.xltx;*.xltm;*.xlt|PowerPoint 模板|*.potx;*.potm"
        };
        if (picker.ShowDialog(_window) != true) return;

        if (await OpenOfficeSessionAsync(picker.FileName, allowPrompt: true) is not { } template) return;
        var session = template.Snapshot.Document.Kind switch
        {
            DocumentKind.Text => DocumentStore.CreateWordFromTemplate(template),
            DocumentKind.Workbook => DocumentStore.CreateWorkbookFromTemplate(template),
            DocumentKind.Presentation => DocumentStore.CreatePresentationFromTemplate(template),
            _ => throw new NotSupportedException("请选择 Word、Excel 或 PowerPoint 的原生模板。")
        };
        AddSession(session, session.DisplayName ?? "模板副本");
    }
}
