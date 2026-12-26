using Jalium.UI;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    private sealed partial class WorkspaceState
    {
        private async Task ImportAttachmentAsync()
        {
            if (_pageId is not { } page || Window.GetWindow(_owner) is not { } window || !CommitPending()) return;
            var session = Session;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "添加图片或附件", Filter = "所有文件|*.*" };
            if (dialog.ShowDialog(window) != true) return;
            var token = _owner._lifetime.Token;
            try
            {
                await using var stream = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read,
                    32 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length is < 1 or > NotesValidation.MaximumAssetBytes) throw new InvalidDataException("附件为空或超过 8 MB。");
                var bytes = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(bytes, token);
                string name = Path.GetFileName(dialog.FileName);
                string ext = Path.GetExtension(name).ToLowerInvariant();
                if (_owner._disposed || _pageId != page || Session != session) return;
                if (ext is ".png" or ".jpeg" or ".jpg")
                {
                    var raster = RasterAsset.Read(bytes);
                    var image = NotesAsset.Create(name, raster.Format == RasterFormat.Png ? "image/png" : "image/jpeg", bytes);
                    double height = Math.Clamp(340d * raster.PixelHeight / raster.PixelWidth + 52, 120, 520);
                    AddCard(new NotesImage(image.Id, name), 340, height, new SetNotesAsset(image));
                    return;
                }
                var original = NotesAsset.Create(name, ext switch
                {
                    ".pdf" => "application/pdf", ".wav" => "audio/wav", _ => "application/octet-stream"
                }, bytes);
                if (ext == ".wav")
                {
                    AddCard(new NotesAttachment(original.Id, name), 460, 165, new SetNotesAsset(original));
                    return;
                }
                NotesAsset? preview = null;
                if (ext == ".pdf")
                {
                    try
                    {
                        using var pdf = await FixedPdfPages.OpenAsync(bytes, token);
                        var pagePreview = await pdf.RenderPreviewAsync(0, new(Zoom: .55), token);
                        using var bitmap = BitmapImage.FromDecodedImage(pagePreview.Image);
                        var png = new PngBitmapEncoder();
                        png.Frames.Add(BitmapFrame.Create(bitmap));
                        using var encoded = new MemoryStream();
                        png.Save(encoded);
                        preview = NotesAsset.Create(name + ".png", "image/png", encoded.GetBuffer().AsSpan(0, checked((int)encoded.Length)));
                    }
                    catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException)) { }
                }
                if (_owner._disposed || _pageId != page || Session != session) return;
                if (preview is null) AddCard(new NotesAttachment(original.Id, name), 320, 112, new SetNotesAsset(original));
                else AddCard(new NotesAttachment(original.Id, "PDF 第 1 页", preview.Id), 340, 405,
                    new SetNotesAsset(original), new SetNotesAsset(preview));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                if (!_owner._disposed) Status = error.Message;
            }
        }

        internal async Task ExportAssetAsync(NotesAsset asset)
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            try
            {
                var extension = Path.GetExtension(asset.FileName).TrimStart('.');
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "另存笔记附件",
                    Filter = "所有文件|*.*",
                    OverwritePrompt = false,
                    DefaultExt = extension is { Length: > 0 and <= 16 } && extension.All(char.IsLetterOrDigit) ? extension : ""
                };
                if (dialog.ShowDialog(window) != true) return;
                await AtomicFile.WriteAsync(dialog.FileName, asset.Bytes.AsMemory(), overwrite: false, _owner._lifetime.Token);
                if (!_owner._disposed) Status = "已保存原附件";
            }
            catch (OperationCanceledException) when (_owner._disposed) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { if (!_owner._disposed) Status = error.Message; }
        }
    }
}
