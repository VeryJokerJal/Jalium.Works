using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Publisher;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private PublisherWorkspace PublisherPane => _publisher ??= new PublisherWorkspace
    {
        OpenDraft = OpenPublicationDraftAsync,
        SaveDraft = SavePublicationDraftAsync,
        ExportPdf = PrintPublicationAsync,
        OpenMigration = OpenLegacyPublicationAsync,
        SaveMigrationReport = SavePublicationReportAsync,
        ExportMigrationPdf = async (plan, token) => await SavePublicationPdfAsync(
            await plan.RenderPdfAsync(acceptLoss: true, token), "PUB 迁移副本", $"重建 {plan.PageCount} 页", token),
        CreateMigrationCopy = document =>
        {
            if (_group.IsChangingWindows || _window.IsClosingWorkspace) return;
            AddSession(DocumentSession.FromDocument(document), $"PUB 迁移副本 {++_untitledSequence}");
        },
        CreateCopy = proof =>
        {
            if (_group.IsChangingWindows || _window.IsClosingWorkspace) return;
            AddSession(DocumentSession.FromDocument(proof.CreatePresentation()),
                $"{proof.Template.Name} · 副本 {++_untitledSequence}");
        }
    };

    private async Task<PublicationMigration?> OpenLegacyPublicationAsync(CancellationToken token)
    {
        var picker = new OpenFileDialog
        {
            Title = "检查旧版出版物", Filter = "Microsoft Publisher 文件 (*.pub)|*.pub", Multiselect = false
        };
        return picker.ShowDialog(_window) == true ? await PublisherSdk.PreviewMigrationAsync(picker.FileName, token) : null;
    }

    private async Task<bool> SavePublicationReportAsync(PublicationMigration plan, CancellationToken token)
    {
        var picker = new SaveFileDialog
        {
            Title = "将迁移报告保存为新文件", DefaultExt = ".txt", Filter = "文本报告 (*.txt)|*.txt", FileName = "PUB 迁移报告.txt"
        };
        if (picker.ShowDialog(_window) != true) return false;
        string path = PublicationDestination(picker.FileName, ".txt");
        await plan.SaveReportAsync(path, token);
        return true;
    }

    private async Task<PublicationDraft?> OpenPublicationDraftAsync(CancellationToken token)
    {
        var picker = new OpenFileDialog { Title = "打开出版草稿", Filter = "出版草稿 (*.jpub)|*.jpub", Multiselect = false };
        return picker.ShowDialog(_window) == true ? await PublisherSdk.OpenDraftAsync(picker.FileName, token) : null;
    }

    private async Task<bool> SavePublicationDraftAsync(PublicationDraft draft, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(draft.List) &&
            await Prompt("保存出版草稿", "草稿会保留单份内容和整份名单，包括没有用于排版的列。", "继续保存", null, "取消",
                "草稿以明文保存在本机。只需分享成品时，可以导出 PDF 或创建可编辑副本。", ContentDialogButton.Close)
                != ContentDialogResult.Primary) return false;
        token.ThrowIfCancellationRequested();
        var picker = new SaveFileDialog
        {
            Title = "保存出版草稿", Filter = "出版草稿 (*.jpub)|*.jpub", DefaultExt = ".jpub",
            FileName = PublisherSdk.CreateTemplate(draft.Kind).Name + ".jpub"
        };
        if (picker.ShowDialog(_window) != true) return false;
        string path = PublicationDestination(picker.FileName, ".jpub");
        await PublisherSdk.SaveDraftAsync(draft, path, overwrite: true, token);
        Inform($"已保存出版草稿「{Path.GetFileName(path)}」。");
        return true;
    }

    private async Task<bool> PrintPublicationAsync(PublicationProof proof, CancellationToken token)
    {
        var result = await proof.RenderPressPdfAsync(token: token);
        return await SavePublicationPdfAsync(result, proof.Template.Name,
            $"共 {proof.Pages[^1].RecordNumber} 份、{proof.Pages.Length} 页", token);
    }

    private async Task<bool> SavePublicationPdfAsync(PdfPressResult result, string name, string details, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var report = result.Report;
        var fontIssues = report.Fonts.Where(font => font.HasDiagnostic)
            .Select(font => $"{font.RequestedFamily} → {font.ResolvedFamily} · {font.Issues}").Distinct().Take(12);
        string summary = PressSummary(report) + string.Concat(fontIssues.Select(line => Environment.NewLine + line));
        if (report.Fonts.Any(font => font.Issues.HasFlag(FixedPageFontIssue.MissingGlyph)))
        {
            await Prompt("出版物缺字", "请安装相应字体后重新检查。", null, null, "返回", summary);
            return false;
        }
        var answer = await Prompt("出版物印前检查",
            $"「{name}」{details}。",
            "选择保存位置", null, "取消", summary,
            report.Notices.IsEmpty ? ContentDialogButton.Primary : ContentDialogButton.Close);
        if (answer != ContentDialogResult.Primary) return false;
        token.ThrowIfCancellationRequested();
        var picker = new SaveFileDialog
        {
            Title = "保存印前 PDF", DefaultExt = ".pdf", Filter = "PDF 文档 (*.pdf)|*.pdf",
            FileName = name + ".pdf"
        };
        if (picker.ShowDialog(_window) != true) return false;
        string path = PublicationDestination(picker.FileName, ".pdf");
        await result.SaveAsync(path, overwrite: true, cancellationToken: token);
        Inform($"已导出「{Path.GetFileName(path)}」，共 {result.Pdf.PageCount} 页。");
        return true;
    }

    private string PublicationDestination(string file, string extension)
    {
        string path = Path.GetFullPath(file);
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"请使用 {extension} 扩展名。");
        if (_group.Tabs.Any(tab => tab.Session.Path is { } source && SamePath(source, path)))
            throw new IOException("保存位置不能覆盖正在打开的文档。");
        return path;
    }

    private async Task<bool> ConfirmPublisherCloseAsync()
    {
        if (_publisher is null) return true;
        if (_publisher.IsSaving) { Inform("出版物正在处理文件，请稍后关闭。"); return false; }
        if (!_publisher.HasUnappliedChanges) return true;
        var draft = _publisher.Draft;
        var answer = await Prompt("保存出版草稿？", "模板中的修改和名单尚未保存。", "保存草稿", "放弃更改", "取消",
            "已经生成的可编辑副本和 PDF 不包含可继续编辑的合并设置。", ContentDialogButton.Close);
        if (!ReferenceEquals(draft, _publisher.Draft) || _publisher.IsSaving) return false;
        if (answer == ContentDialogResult.Secondary) return true;
        if (answer == ContentDialogResult.Primary && await _publisher.SaveDraftAsync()) return true;
        Navigate(WorkspacePage.Publisher);
        return false;
    }
}
