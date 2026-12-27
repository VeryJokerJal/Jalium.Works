using System.Text;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private async Task ExportPressPdfAsync(DocumentTab tab, DocumentSnapshot snapshot, string output, WorksheetPrintSource? source)
    {
        var setup = new PdfPressSettings();
        setup.Configure(snapshot);
        var environment = FixedPageSettings.Capture() with { WorksheetSource = source };
        while (!_closing && !_lifetime.IsCancellationRequested && Tabs.Contains(tab))
        {
            var dialog = new ContentDialog
            {
                Title = "印前输出", Content = setup, MaxWidth = 565,
                PrimaryButtonText = "检查印前设置", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = setup.CanPrepare
            };
            void Update(object? sender, EventArgs e) => dialog.IsPrimaryButtonEnabled = setup.CanPrepare;
            setup.OptionsChanged += Update;
            dialog.PrimaryButtonClick += (_, e) => e.Cancel = !setup.CanPrepare;
            try
            {
                if (await _window.ShowContentDialogAsync(dialog) != ContentDialogResult.Primary) return;
            }
            finally
            {
                setup.OptionsChanged -= Update;
                dialog.Content = null;
            }
            if (_closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab) || !setup.TryPrepare(out var options)) return;
            Inform("正在检查颜色、字体与图片分辨率…");
            PdfPressResult result;
            try
            {
                result = await DocumentOutput.RenderPressPdfAsync(snapshot, tab.Title, options, environment, _lifetime.Token);
            }
            catch (ArgumentException error)
            {
                setup.ShowError(error.Message);
                Inform("请调整印前设置。");
                continue;
            }
            if (_closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab)) return;
            var report = result.Report;
            var review = await Prompt("印前检查", $"「{Path.GetFileName(output)}」共 {result.Pdf.PageCount} 页，{report.Notices.Length} 条提示。",
                "保存 PDF", "调整设置", "取消", PressSummary(report),
                report.Notices.IsEmpty ? ContentDialogButton.Primary : ContentDialogButton.Close);
            if (review == ContentDialogResult.Secondary) continue;
            if (review != ContentDialogResult.Primary || _closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab))
            {
                Inform("已取消印前输出。");
                return;
            }
            if (tab.Session.Snapshot.Revision != result.Pdf.Revision)
                throw new InvalidOperationException("检查期间文档已经修改，请重新导出。");
            if (_group.Tabs.Any(other => other.Session.Path is { } path && SamePath(path, output)))
                throw new IOException("导出位置不能覆盖正在打开的文档。");
            await result.SaveAsync(output, overwrite: true, cancellationToken: _lifetime.Token);
            Inform($"已导出印前文件「{Path.GetFileName(output)}」，共 {result.Pdf.PageCount} 页。");
            return;
        }
    }

    internal static string PressSummary(PdfPressReport report)
    {
        var text = new StringBuilder();
        text.AppendLine($"PDF {report.PdfVersion} · {(report.Options.Grayscale ? "灰度" : report.RgbProfile)} · 未做 PDF/X 认证");
        var first = report.Pages[0];
        string size = report.Pages.All(page => page.TrimWidth == first.TrimWidth && page.TrimHeight == first.TrimHeight)
            ? "成品尺寸" : "多种纸张，首页成品尺寸";
        text.AppendLine($"{size} {first.TrimWidth * 25.4 / 72:0.##} × {first.TrimHeight * 25.4 / 72:0.##} 毫米");
        text.AppendLine($"每边出血 {report.Options.Bleed.Left * 25.4 / 72:0.##} 毫米 · 使用 {report.Fonts.Length} 种字体");
        if (report.LowestImageDpi is { } dpi)
            text.AppendLine($"放置图片 {report.ImagePlacements} 次 · 最低分辨率 {dpi:0.#} dpi");
        foreach (var ink in report.Inks)
        {
            string target = ink.Disposition switch
            {
                PdfInkDisposition.Separation => $"专色「{ink.Mapping.SpotName}」",
                PdfInkDisposition.ProcessCmyk when ink.Mapping.Process is { } c =>
                    $"CMYK {c.Cyan:P0} / {c.Magenta:P0} / {c.Yellow:P0} / {c.Black:P0}",
                PdfInkDisposition.ConvertedToSrgb => $"sRGB {ink.Preview.Hex}",
                _ => "未使用"
            };
            text.AppendLine($"{ink.Mapping.Source.Hex} → {target} · 绘制 {ink.PaintCount} 次");
        }
        if (!report.Notices.IsEmpty) text.AppendLine();
        foreach (var notice in report.Notices) text.AppendLine("• " + notice.Message);
        return text.ToString().TrimEnd();
    }
}
