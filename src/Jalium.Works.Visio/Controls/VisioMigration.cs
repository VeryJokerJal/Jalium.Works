using Jalium.UI;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Visio;

public sealed partial class VisioWorkspace
{
    public Task PreviewMigrationAsync(string path, CancellationToken token = default) =>
        ShowMigrationAsync(Path.GetFullPath(path), token);

    /// <summary>Inspect an already parsed source without opening a local file or modifying the current session.</summary>
    public void PreviewMigration(DiagramMigration preview, string sourceName)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        if (!view.Editable) throw new InvalidOperationException("请先打开绘图页并完成当前编辑。");
        view.ShowMigration(preview, Path.GetFileName(sourceName));
    }

    private async Task ShowMigrationAsync(string path, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (view.Busy || view.Dirty) throw new InvalidOperationException("请先完成当前编辑。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        if (Session is null) await LoadAsync(StoragePath, true, linked.Token);
        if (!view.Editable) throw new InvalidOperationException("请先完成当前编辑。");
        await view.LoadMigration(path, linked.Token);
    }

    private sealed record ImportRow(string Title, string Description)
    {
        internal static ImportRow Describe(DiagramImportIssue issue)
        {
            var title = issue.Code switch
            {
                "BINARY_VSD" => "旧版二进制图示",
                "FILE_LIMIT" => "文件大小超出范围",
                "PACKAGE_INVALID" => "无法读取图示内容",
                "FORMAT" => "文件类型",
                "VBA" => "宏与 VBA",
                "EXTERNAL" => "外部链接",
                "SIGNATURE" => "数字签名",
                "MEDIA" => "图片与附件",
                "STYLE" => "形状与样式",
                "FORMULAS" or "EXPRESSION_LIMIT" => "公式与缓存",
                "MASTER_GROUP" or "MASTER_MISSING" => "母形状",
                "ROUTING" or "GLUE" or "CONNECTOR" => "连接线",
                "BACKGROUND" => "背景页",
                "POSITION" or "BOUNDS" or "ROTATION" => "位置与尺寸",
                "GROUP" => "组合对象",
                "LAYERS" => "图层",
                "TEXT" => "形状文字",
                "DATA" => "形状数据",
                _ => "兼容性提示"
            };
            return new(issue.Location == "文件" ? title : $"{title}   ·   {issue.Location}", issue.Message);
        }
    }

    private sealed partial class View
    {
        private DiagramMigration? import;
        private int importIndex;
        private bool acknowledged;
        public Visibility ImportPanel => Visible(mode == "Import");
        public Visibility ImportReady => Visible(import?.CanSave == true);
        public Visibility AcceptanceRequired => Visible(import is { CanSave: true, RequiresConfirmation: true });
        public Visibility ImportPlaceholder => Visible(import?.CanSave == true && PreviewItems.Length == 0);
        public string PreviewHint { get; private set; } = "";
        public bool CanImport => Ready && import?.CanSave == true && (!import.RequiresConfirmation || acknowledged);
        public bool Acknowledged => acknowledged;
        public Visibility AcceptanceMark => Visible(acknowledged);
        public double ReportHeight => import?.CanSave == false ? 98 : 221;
        public string ReportHeading => import?.CanSave == false ? "兼容性报告" : $"兼容性报告  ·  {ImportIssues.Length} 项";
        public bool PreviousAvailable => importIndex > 0;
        public bool NextAvailable => import?.Draft?.Pages.Length > importIndex + 1;
        public string ImportName { get; private set; } = "";
        public string ImportSummary => import?.Draft is { } d
            ? $"{import.Format.ToString().ToUpperInvariant()}   ·   {d.Pages.Length} 页   ·   {d.Pages.Sum(p => p.Shapes.Length)} 个形状   ·   {d.Pages.Sum(p => p.Connectors.Length)} 条连线"
            : "无法导入";
        public string ImportPageName => import?.Draft is { } d ? $"{importIndex + 1} / {d.Pages.Length}    {d.Pages[importIndex].Name}" : "";
        public string AcceptLabel => acknowledged ? "已确认兼容性限制" : "确认兼容性限制";
        public double PreviewWidth { get; private set; }
        public double PreviewHeight { get; private set; }
        public DrawingItem[] PreviewItems { get; private set; } = [];
        public ImportRow[] ImportIssues { get; private set; } = [];

        internal async Task LoadMigration(string path, CancellationToken cancel)
        {
            ResetTool();
            Busy = true;
            StateChanged();
            Message = "正在检查图示…";
            try
            {
                var preview = await Task.Run(() => VisioSdk.PreviewMigrationAsync(path, cancel), cancel);
                cancel.ThrowIfCancellationRequested();
                ShowMigration(preview, Path.GetFileName(path));
            }
            finally
            {
                Busy = false;
                if (!token.IsCancellationRequested) StateChanged();
            }
        }

        internal void ShowMigration(DiagramMigration preview, string name)
        {
            ResetTool();
            try
            {
                import = preview;
                ImportName = name;
                ImportIssues = import.Issues.Select(ImportRow.Describe).ToArray();
                importIndex = 0;
                acknowledged = false;
                mode = "Import";
                PreviewPage();
                Changed(nameof(ImportName), nameof(ImportSummary), nameof(ImportIssues), nameof(ImportReady),
                    nameof(CanImport), nameof(AcceptanceRequired), nameof(Acknowledged), nameof(AcceptLabel),
                    nameof(AcceptanceMark), nameof(ReportHeight), nameof(ReportHeading));
                PanelsChanged();
                owner.FocusPanel(mode, true);
                Message = "只读预览，原文件保持不变";
            }
            catch
            {
                if (mode == "Import") ResetTool(); else ClearImport();
                throw;
            }
        }

        private void PreviewPage()
        {
            PreviewItems = [];
            PreviewWidth = PreviewHeight = 0;
            if (import?.Draft is { } doc)
            {
                var page = doc.Pages[importIndex];
                double ratio = Math.Min(264 / page.Width, 159 / page.Height);
                PreviewWidth = page.Width * ratio;
                PreviewHeight = page.Height * ratio;
                if (page.Shapes.Length + page.Connectors.Length <= 500)
                {
                    PreviewItems = Thumbnail(VisioSdk.GetScene(doc, page.Id, token: token), ratio);
                    PreviewHint = "此页没有可见的形状";
                }
                else PreviewHint = "此页超过 500 个对象，已略过缩略图";
            }
            Changed(nameof(PreviewItems), nameof(PreviewWidth), nameof(PreviewHeight), nameof(ImportPageName),
                nameof(PreviousAvailable), nameof(NextAvailable), nameof(PreviewHint), nameof(ImportPlaceholder));
        }

        private void ClearImport()
        {
            import = null;
            importIndex = 0;
            ImportIssues = [];
            PreviewItems = [];
            ImportName = "";
            Message = "已关闭导入预览";
            acknowledged = false;
            Changed(nameof(ImportIssues), nameof(PreviewItems), nameof(ImportName), nameof(CanImport));
        }

        private void AcceptImport()
        {
            acknowledged = !acknowledged;
            Changed(nameof(Acknowledged), nameof(AcceptanceMark), nameof(AcceptLabel), nameof(CanImport));
        }

        private async void SaveImport(bool report)
        {
            if (import is not { } preview || (!report && !CanImport) || Window.GetWindow(owner) is not { } window) return;
            try
            {
                string fileName = Path.GetFileNameWithoutExtension(ImportName);
                var picker = new Microsoft.Win32.SaveFileDialog
                {
                    Title = report ? "导出兼容性报告" : "另存并打开图示",
                    Filter = report ? "文本报告|*.txt" : "可编辑图示|*.jdiagram",
                    FileName = fileName + (report ? "-兼容性.txt" : ".jdiagram")
                };
                if (picker.ShowDialog(window) != true) return;
                string path = Path.GetFullPath(picker.FileName);
                if (Path.GetExtension(path).Length == 0) path += report ? ".txt" : ".jdiagram";
                Busy = true;
                StateChanged();
                if (report)
                {
                    await preview.SaveReportAsync(path, token);
                    InputError = "报告已保存。";
                }
                else
                {
                    await preview.SaveCopyAsync(path, acknowledged, token);
                    token.ThrowIfCancellationRequested();
                    Busy = false;
                    await owner.OpenAsync(path, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e) when (Expected(e)) { InputError = e.Message; }
            finally
            {
                Busy = false;
                if (!token.IsCancellationRequested) StateChanged();
            }
        }
    }
}
