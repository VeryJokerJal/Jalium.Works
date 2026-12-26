using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    /// <summary>Displays a migration report. Only the review panel's confirmation command changes a notebook.</summary>
    public Task ReviewImportAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken token = default)
    {
        if (!Dispatcher.CheckAccess()) throw new InvalidOperationException("请在笔记工作区的 UI 线程中打开导入预览。");
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _state.ReviewImportAsync(name, bytes, token);
    }

    private sealed partial class WorkspaceState
    {
        private NotesImportPreview? _import;
        private NotesMigrationReport? _report;
        private Guid _transferTarget;
        private long _transferRevision;
        private string _progress = "";
        public string ProgressText { get => _progress; set => Set(ref _progress, value); }
        public Visibility CanImport => Visible(HasSection && !Locked);
        public Visibility TransferPanel => Visible(_panel == "Transfer");
        public Visibility CanTransfer => Visible(_report?.CanProceed == true);
        public Visibility PrivateCopy => Visible(Opened && _panel == "Copy");
        public string TransferTitle => _report?.Title ?? "";
        public string TransferMessage => _report?.Summary ?? "";
        public string TransferCommand => _import is null ? "选择保存位置" : "导入新页面";
        public string TransferInfo
        {
            get
            {
                if (_report is not { CanProceed: true } report) return "未更改当前笔记";
                string name = report.Format switch
                {
                    NotesFormat.PagePackage => "Works 页面包", NotesFormat.Jpeg => "JPEG", _ => report.Format.ToString().ToUpperInvariant()
                };
                string destination = _import is null ? "" : $"  →  {SectionTitle}";
                string files = report.Files == 0 ? "" : $"   ·   {report.Files} 个文件";
                return $"{name}   ·   {report.Objects} 个对象{files}{destination}";
            }
        }

        private void ClearTransfer()
        {
            _report = null;
            _import = null;
            _transferTarget = Guid.Empty;
            _transferRevision = 0;
        }

        private void ReviewExport(NotesFormat format)
        {
            if (Session is null || _pageId is not { } page || _panel != "Copy") return;
            var current = Session.Snapshot;
            _report = NotesSdk.DescribeExport(current, page, format);
            _import = null;
            _transferTarget = page;
            _transferRevision = current.Revision;
            ShowPanel("Transfer");
        }

        private async Task PickImportAsync()
        {
            if (_panel != "New" || Window.GetWindow(_owner) is not { } window || Locked || !HasSection) return;
            var token = _owner._lifetime.Token;
            try
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "导入笔记页面",
                    Filter = "笔记来源|*.html;*.htm;*.pdf;*.png;*.jpg;*.jpeg;*.zip;*.one;*.onetoc2;*.onepkg|所有文件|*.*"
                };
                if (picker.ShowDialog(window) != true) return;
                var session = Session;
                var path = picker.FileName;
                var format = NotesSdk.IdentifyFormat(path);
                byte[] data = [];
                if (NotesSdk.Formats.Any(f => f.Format == format && f.CanImportPage))
                {
                    Working = true;
                    ProgressText = "正在读取文件…";
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        32 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var size = format is NotesFormat.PagePackage or NotesFormat.Html
                        ? NotesValidation.MaximumStoreBytes : NotesValidation.MaximumAssetBytes;
                    if (input.Length > size) throw new InvalidDataException($"此格式最多可导入 {size / (1024 * 1024)} MiB。");
                    data = new byte[(int)input.Length];
                    await input.ReadExactlyAsync(data, token);
                    Working = false;
                }
                if (!_owner._disposed && Session == session) await ReviewImportAsync(path, data, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e) when (Expected(e)) { if (!_owner._disposed) PanelError = e.Message; }
            finally { Working = false; }
        }

        internal async Task ReviewImportAsync(string name, ReadOnlyMemory<byte> data, CancellationToken cancellation)
        {
            if (Working || Session is not { } session || CurrentSection is not { } section || Locked)
                throw new InvalidOperationException("请先选择已解锁的目标分区。");
            if (!CommitPending()) throw new InvalidOperationException(Status);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_owner._lifetime.Token, cancellation);
            var token = linked.Token;
            long revision = session.Snapshot.Revision;
            if (_panel != "New") ShowPanel("New", "PART_NewNote");
            Working = true;
            ProgressText = "正在检查文件和版面…";
            try
            {
                var preview = await NotesSdk.ReviewImportAsync(name, data, token);
                if (preview.Report is { Format: NotesFormat.Pdf, CanProceed: true })
                    preview = await PrintoutAsync(preview, token);
                token.ThrowIfCancellationRequested();
                if (_owner._disposed || Session != session) return;
                _import = preview;
                _report = preview.Report;
                _transferRevision = revision;
                _transferTarget = section.Id;
                Working = false;
                ShowPanel("Transfer", "PART_NewNote");
            }
            finally { Working = false; }
        }

        private async Task<NotesImportPreview> PrintoutAsync(NotesImportPreview source, CancellationToken token)
        {
            var images = new List<ReadOnlyMemory<byte>>();
            var pdf = source.Files.Single();
            int count = 0;
            long bytes = pdf.Bytes.Length, pixels = 0;
            try
            {
                using var pages = await FixedPdfPages.OpenAsync(pdf.Bytes, token);
                count = pages.PageCount;
                for (int i = 0; i < Math.Min(24, count); i++)
                {
                    ProgressText = $"正在生成第 {i + 1} 页打印稿，共 {count} 页…";
                    var preview = await pages.RenderPreviewAsync(i, new(Zoom: 1, FitWidth: 590, FitHeight: 700), token);
                    if ((pixels += (long)preview.Image.Width * preview.Image.Height) > 32_000_000) break;
                    using var bitmap = BitmapImage.FromDecodedImage(preview.Image);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var encoded = new MemoryStream();
                    encoder.Save(encoded);
                    if (encoded.Length is < 1 or > NotesValidation.MaximumAssetBytes ||
                        (bytes += encoded.Length) > NotesValidation.MaximumTotalAssets) break;
                    images.Add(encoded.ToArray());
                }
                if (images.Count > 0)
                    return await Task.Run(() => NotesSdk.AddPdfPrintout(source, count, images, token), token);
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                token.ThrowIfCancellationRequested();
            }
            return new(NotesFormat.Pdf, source.Report.Title, source.PageId, source.Objects, source.Files,
                ["此 PDF 无法生成打印稿，可能需要密码或平台渲染支持。确认后仅保留原始附件。"]);
        }

        private async Task TransferAsync()
        {
            if (Working || _panel != "Transfer" || Session is not { } session || _report is not { CanProceed: true } report)
                return;
            var token = _owner._lifetime.Token;
            try
            {
                if (_import is not null)
                {
                    var imported = session.ImportPage(_transferRevision, _transferTarget, _import);
                    Dismiss();
                    Query = "";
                    SelectNode(imported.PageId);
                    Browse(false);
                    _owner.ResetViewport();
                    Status = "已导入新页面，原文件保持不变";
                    return;
                }
                if (Window.GetWindow(_owner) is not { } window) return;
                string ext = report.Format switch
                {
                    NotesFormat.Html => ".html", NotesFormat.Pdf => ".pdf", NotesFormat.Png => ".png",
                    NotesFormat.PagePackage => ".zip", _ => throw new NotSupportedException()
                };
                string title = string.Concat(report.Title.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch))).Trim(' ', '.');
                if (title.Length > 96) title = title[..(char.IsHighSurrogate(title[95]) ? 95 : 96)];
                var save = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "导出笔记页面", FileName = (title.Length == 0 ? "笔记" : title) + ext,
                    Filter = $"笔记页面|*{ext}", OverwritePrompt = false
                };
                if (save.ShowDialog(window) != true) return;
                string path = Path.GetFullPath(save.FileName);
                if (Path.GetExtension(path).Length == 0) path += ext;
                if (File.Exists(path)) throw new IOException("文件已存在，请换一个名称。");
                Working = true;
                ProgressText = "正在导出当前页面…";
                using var grant = session.SharePage(_transferRevision, _transferTarget, NotesShareRights.All, allowProtectedContent: true);
                await grant.SaveAsync(report.Format, path, token: token);
                if (_owner._disposed || Session != session) return;
                Working = false;
                Dismiss();
                Status = "已导出 " + Path.GetFileName(path);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (Expected(error))
            {
                if (!_owner._disposed && Session == session) PanelError = error.Message;
            }
            finally { Working = false; }
        }
    }
}
