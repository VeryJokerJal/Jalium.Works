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

    private static readonly string PresentationSaveFilter = string.Join('|', PresentationDestinations.Select(option => SaveFilter(option)));

    private static string SaveFilter((DocumentFormat Format, string Label) option) =>
        $"{FormatLabel(option)}|*{DocumentStore.Extension(option.Format)}";

    private static string FormatLabel((DocumentFormat Format, string Label) option) =>
        $"{option.Label} (*{DocumentStore.Extension(option.Format)})";

    private static DocumentFormat PreferredPresentationSaveFormat(DocumentFormat? source, PresentationDocument deck) =>
        source is { } format && (format.IsPresentationPackage() || format == DocumentFormat.Odp)
            ? format : deck.VbaProject is null ? DocumentFormat.Pptx : DocumentFormat.Pptm;

    private static int PresentationFilterIndex(DocumentFormat format) => Array.FindIndex(PresentationDestinations,
        option => option.Format == format) + 1;

    private async Task<DocumentFormat?> SelectPresentationSaveFormatAsync(DocumentFormat initial)
    {
        var picker = new PresentationFormatPicker
        {
            Formats = PresentationDestinations.Select(option => FormatLabel(option)).ToArray(),
            SelectedIndex = PresentationFilterIndex(initial) - 1
        };
        var result = await _window.ShowContentDialogAsync(new ContentDialog
        {
            Title = "保存演示文稿", Content = picker, PrimaryButtonText = "选择位置", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        });
        return result == ContentDialogResult.Primary && (uint)picker.SelectedIndex < PresentationDestinations.Length
            ? PresentationDestinations[picker.SelectedIndex].Format : null;
    }

    private void StartInitialSlideShow(string path)
    {
        if (FindOpenTab(Path.GetFullPath(path)) is not { Editor: PowerPointEditor editor } tab ||
            tab.Session.SourceFormat is not (DocumentFormat.Ppsx or DocumentFormat.Ppsm)) return;

        _ = tab.Workspace.Window.Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(tab.Workspace.ActiveTab, tab)) editor.StartSlideShow();
        });
    }

    private async Task NewFromPresentationTemplateAsync()
    {
        var picker = new OpenFileDialog
        {
            Title = "从本地 PowerPoint 模板新建",
            Filter = "PowerPoint 模板 (*.potx;*.potm)|*.potx;*.potm"
        };
        if (picker.ShowDialog(_window) != true) return;

        var template = await DocumentStore.OpenAsync(picker.FileName, _lifetime.Token);
        var session = DocumentStore.CreatePresentationFromTemplate(template);
        AddSession(session, session.DisplayName ?? "演示文稿 副本");
    }
}
