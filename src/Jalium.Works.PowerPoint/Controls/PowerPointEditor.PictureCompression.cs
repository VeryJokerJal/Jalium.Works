using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed class PictureCompressionTools : Bindable
    {
        private static readonly int[] TargetResolutions = [96, 150, 220];
        private readonly PowerPointEditor _owner;
        private readonly LatestUiRequest _requests = new();
        private CompressionInput? _input;
        private PictureCompressionPreview? _preview;
        private string _status = "";
        private int _resolutionIndex = 1;
        private bool _saving;
        private PresentationDocument? _copyDocument;
        private bool _canSaveCopy;

        internal PictureCompressionTools(PowerPointEditor owner)
        {
            _owner = owner;
            Open = new(Begin, () => Selected is not null && _input is null);
            Cancel = new(() => Close(), () => _input is not null);
            Apply = new(Commit, () => _preview is { CanApply: true });
            Restore = new(RestorePicture, () => Selected?.OriginalPictureAssetId is not null);
            SaveCopy = new(() => _ = SaveCopyAsync(), () => _canSaveCopy && !_saving);
        }

        private SlideObject? Selected => _owner._stage?.IsCroppingPicture == true ? null : _owner.EditablePicture is
            { Visual: null, AssetId: not null } picture ? picture : null;

        public WorksCommand Open { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Restore { get; }
        public WorksCommand SaveCopy { get; }
        public string[] Resolutions { get; } = ["屏幕 · 96 ppi", "文档 · 150 ppi", "印刷 · 220 ppi"];
        public int ResolutionIndex
        {
            get => _resolutionIndex;
            set
            {
                if ((uint)value < TargetResolutions.Length && Set(ref _resolutionIndex, value) && _input is { } input)
                    _ = PreviewAsync(input);
            }
        }

        public Visibility LaunchVisibility => UiState.Visible(Selected is not null && _input is null);
        public Visibility PanelVisibility => UiState.Visible(_input is not null);
        public Visibility RestoreVisibility => UiState.Visible(Selected?.OriginalPictureAssetId is not null);
        public Visibility SaveCopyVisibility => UiState.Visible(_canSaveCopy);
        public Visibility ResultVisibility => UiState.Visible(_preview is { CanApply: true });
        public string Before => _input is { } input && input.Picture.AssetId is { } id && input.Deck.Assets.TryGetValue(id, out var asset)
            ? Details(asset.PixelWidth, asset.PixelHeight, asset.Bytes.Length) : "";
        public string After => _preview is { } result ? Details(result.AfterWidth, result.AfterHeight, result.AfterBytes) : "";
        public string Savings => _preview is { CanApply: true } result
            ? $"节省 {Size(result.BeforeBytes - result.AfterBytes)}" : "";
        public string Status => _status;
        public Visibility StatusVisibility => UiState.Visible(_status.Length != 0);

        private static string Details(int width, int height, int bytes) => $"{width} × {height} · {Size(bytes)}";
        private static string Size(long bytes) => bytes < 1024 ? $"{bytes} B" :
            bytes < 1024 * 1024 ? $"{bytes / 1024d:0.#} KB" : $"{bytes / (1024d * 1024):0.##} MB";

        private void Begin()
        {
            if (!_owner.TryCommitPendingInput() || Selected is not { } picture || _owner.CurrentSlide is not { } slide ||
                _owner.Session is not { } session || _owner._document is not { } deck) return;
            _input = new(session, deck, slide, picture, session.Snapshot.Revision);
            RefreshBindings();
            _ = PreviewAsync(_input);
        }

        private async Task PreviewAsync(CompressionInput input)
        {
            using var request = _requests.Begin();
            if (request is null) return;
            int dpi = TargetResolutions[_resolutionIndex];
            _preview = null;
            _status = "正在计算压缩效果…";
            RefreshBindings();

            try
            {
                var preview = await Task.Run(() => PowerPointSdk.PreparePictureCompression(input.Deck, input.Revision,
                    input.Slide, input.Picture.Id, dpi, request.Token), request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _preview = preview;
                    _status = preview.CanApply ? "编辑稿会保留原图。" : "当前图片已经较小。可试用更低的分辨率。";
                    RefreshBindings();
                });
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or NotSupportedException or IOException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _status = error.Message;
                    RefreshBindings();
                });
            }
        }

        private void Commit()
        {
            if (!_owner.TryCommitPendingInput() || _input is not { } input || _preview is not { CanApply: true } plan)
                return;
            var edit = PowerPointSdk.ApplyPictureCompression(input.Deck, input.Slide, input.Picture, plan);
            if (_owner.ExecutePictureEdit(input.Session, input.Session.Snapshot, input.Deck, edit)) Close();
        }

        private void RestorePicture()
        {
            if (!_owner.TryCommitPendingInput() || Selected is not { OriginalPictureAssetId: not null } picture ||
                _owner.CurrentSlide is not { } slide || _owner._document is not { } deck ||
                _owner.Session is not { } session) return;
            var edit = PowerPointSdk.PictureChange(deck, slide, PowerPointSdk.UseOriginalPicture(picture));
            _owner.ExecutePictureEdit(session, session.Snapshot, deck, edit);
        }

        private async Task SaveCopyAsync()
        {
            if (!_owner.TryCommitPendingInput() || _owner.Session is not { } session ||
                Window.GetWindow(_owner) is not { } window) return;
            var snapshot = session.Snapshot;
            _saving = true;
            SaveCopy.Requery();
            try
            {
                var folder = Path.GetDirectoryName(session.Path);
                bool works = session.Path?.EndsWith(".jwork", StringComparison.OrdinalIgnoreCase) == true;
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "保存压缩副本",
                    InitialDirectory = Directory.Exists(folder) ? folder! : "",
                    DefaultExt = works ? ".jwork" : ".pptx",
                    Filter = "PowerPoint 演示文稿 (*.pptx)|*.pptx|Works 文件 (*.jwork)|*.jwork",
                    FilterIndex = works ? 2 : 1
                };
                if (dialog.ShowDialog(window) != true) return;

                var destination = Path.GetFullPath(dialog.FileName);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (destination.Equals(session.Path, comparison))
                    throw new IOException("请为压缩副本选择不同的文件名，以保留编辑稿。");
                var format = Path.GetExtension(destination).ToLowerInvariant() switch
                {
                    ".pptx" => DocumentFormat.Pptx,
                    ".jwork" => DocumentFormat.Works,
                    _ => throw new IOException("请选择 PPTX 或 JWORK 文件。")
                };
                bool allowLoss = false;
                var preview = DocumentStore.PreviewSave(session, format);
                if (preview.RequiresConfirmation)
                {
                    var confirmation = new ContentDialog
                    {
                        Title = "检查兼容性提示", PrimaryButtonText = "保存副本", CloseButtonText = "取消",
                        Content = new TextBlock
                        {
                            Text = string.Join("\n", preview.Notices.Take(8).Select(notice => notice.Message).Distinct()),
                            TextWrapping = TextWrapping.Wrap
                        }
                    };
                    allowLoss = await confirmation.ShowAsync() == ContentDialogResult.Primary;
                    if (!allowLoss) return;
                }
                if (!ReferenceEquals(session, _owner.Session))
                    throw new EditConflictException("当前演示文稿已变化，请重新保存压缩副本。");
                var receipt = await AtomicFile.WriteAsync(destination, File.Exists(destination),
                    (stream, token) => DocumentStore.WriteCompactPresentationCopyAsync(session, stream, format, snapshot.Revision, allowLoss, token));
                _owner.Report?.Invoke($"已保存压缩副本 · {Size(receipt.ByteLength)}。");
            }
            catch (Exception error) when (error is not OutOfMemoryException) { _owner.Report?.Invoke(error.Message); }
            finally
            {
                _saving = false;
                SaveCopy.Requery();
            }
        }

        internal bool Close()
        {
            if (_input is null) return false;
            _requests.Cancel();
            _input = null;
            _preview = null;
            _status = "";
            RefreshBindings();
            return true;
        }

        internal void Refresh()
        {
            if (!ReferenceEquals(_copyDocument, _owner._document))
            {
                _copyDocument = _owner._document;
                _canSaveCopy = _copyDocument is { } deck && PresentationDocument.SourceObjects(deck.Slides, deck.Design)
                    .Any(item => item.OriginalPictureAssetId is not null);
            }
            if (_input is { } input && (!ReferenceEquals(input.Session, _owner.Session) ||
                !ReferenceEquals(input.Deck, _owner._document) || _owner.CurrentSlide?.Id != input.Slide.Id ||
                Selected?.Id != input.Picture.Id))
                Close();
            RefreshBindings();
        }

        private void RefreshBindings()
        {
            Notify(nameof(LaunchVisibility)); Notify(nameof(PanelVisibility)); Notify(nameof(RestoreVisibility));
            Notify(nameof(SaveCopyVisibility)); Notify(nameof(ResultVisibility)); Notify(nameof(Before)); Notify(nameof(After));
            Notify(nameof(Savings)); Notify(nameof(Status)); Notify(nameof(StatusVisibility));
            Open.Requery(); Cancel.Requery(); Apply.Requery(); Restore.Requery(); SaveCopy.Requery();
        }

        private sealed record CompressionInput(DocumentSession Session, PresentationDocument Deck, Slide Slide, SlideObject Picture, long Revision);
    }
}
