using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public sealed record PresentationPublishRequest(Guid DocumentId, long Revision, DocumentFormat SuggestedFormat);
public sealed record PresentationPublishDestination(string Path, bool Overwrite = false);

public partial class PowerPointEditor
{
    /// <summary>Optional host picker for a final slideshow copy. Return null to cancel.
    /// Set Overwrite only for an existing file the user has agreed to replace.</summary>
    public Func<PresentationPublishRequest, Task<PresentationPublishDestination?>>? SelectFinalCopyAsync { get; set; }

    private sealed class ProtectionTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private PresentationProtectionInfo? _info;
        private bool _open, _saving;

        internal ProtectionTools(PowerPointEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => owner.Session is not null);
            Dismiss = new(Close);
            Publish = new(() => _ = PublishAsync(), () => !_saving && owner.CanEdit);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand Publish { get; }
        public bool IsOpen => _open;
        public Visibility PanelVisibility => UiState.Visible(_open);
        public Visibility EditableVisibility => UiState.Visible(_owner.CanEdit);
        public Visibility ReadOnlyVisibility => UiState.Visible(!_owner.CanEdit);
        public string Heading => _info switch
        {
            { HasModificationPassword: true } => "限制编辑",
            { IsMarkedAsFinal: true } => "最终版 · 只读",
            { IsReadOnly: true } => "只读放映",
            _ => "可编辑原稿"
        };
        public string FileType => _info?.IsSlideShowFile == true ? "放映文件" : "演示文稿";
        public string NotesPrompt => _owner.CanEdit ? "添加备注" : "此页无演讲备注";
        public string PasswordStatus => _info switch
        {
            { HasModificationPassword: true, HasOpenPassword: true } => "打开和修改均设有密码",
            { HasModificationPassword: true } => "设有修改密码",
            { HasOpenPassword: true } => "已用打开密码加密",
            _ => "未检测到密码"
        };
        public string SignatureStatus => _info?.SignatureStatus switch
        {
            PresentationSignatureStatus.PresentUnverified => "检测到签名 · 未验证",
            PresentationSignatureStatus.NoneDetected => "未检测到文档签名",
            _ => _owner.Session?.SourceFormat is null ? "尚无源文件" : "未检查签名"
        };
        public string Description => _info switch
        {
            { HasModificationPassword: true, IsMarkedAsFinal: true } => "此最终版设有修改密码。可放映或保存同格式原样副本。",
            { HasModificationPassword: true } => "此文件设有修改密码。可放映或保存同格式原样副本。",
            { IsMarkedAsFinal: true } => "此文件已标记为最终版。可浏览、查找和放映，修改请使用原稿。",
            { IsReadOnly: true } => "本次会话仅供查看和放映。排练计时与编辑已停用。",
            { SignatureStatus: PresentationSignatureStatus.PresentUnverified } => "新副本会移除原签名。发布前请核对兼容性提示。",
            { HasOpenPassword: true } => "发布副本将沿用原稿的打开密码，并标记为最终版。",
            _ => "发布的副本将标记为最终版，在 Works 中只读打开。最终版标记不提供加密。"
        };
        public string PublishLabel => _saving ? "正在发布…" : "发布放映副本";

        internal void Refresh()
        {
            Toggle.Requery();
            Publish.Requery();
            var next = _owner.Session is { Snapshot.Document: PresentationDocument } session
                ? PowerPointSdk.GetProtection(session) : null;
            if (next == _info) return;
            _info = next;
            Notify(nameof(Heading));
            Notify(nameof(EditableVisibility));
            Notify(nameof(ReadOnlyVisibility));
            Notify(nameof(PasswordStatus));
            Notify(nameof(SignatureStatus));
            Notify(nameof(Description));
            Notify(nameof(FileType));
            Notify(nameof(NotesPrompt));
        }

        internal void Close() => SetOpen(false);

        private void TogglePanel()
        {
            if (_open) { Close(); return; }
            if (!_owner.TryCommitPendingInput()) return;
            _owner._tools.PageSize.Close();
            Refresh();
            SetOpen(true);
        }

        private void SetOpen(bool value)
        {
            if (!Set(ref _open, value, nameof(IsOpen))) return;
            Notify(nameof(PanelVisibility));
        }

        private async Task PublishAsync()
        {
            if (_saving || !_owner.CanEdit || !_owner.TryCommitPendingInput() || _owner.Session is not { } session ||
                Window.GetWindow(_owner) is not { } window) return;
            var snapshot = session.Snapshot;
            if (snapshot.Document is not PresentationDocument deck) return;
            _saving = true;
            Publish.Requery();
            Notify(nameof(PublishLabel));
            try
            {
                bool macro = deck.VbaProject is not null || session.SourceFormat is DocumentFormat.Pptm or DocumentFormat.Potm or DocumentFormat.Ppsm;
                var request = new PresentationPublishRequest(deck.Id, snapshot.Revision, macro ? DocumentFormat.Ppsm : DocumentFormat.Ppsx);
                var destination = _owner.SelectFinalCopyAsync is { } choose ? await choose(request) :
                    PickFinalCopyDestination(window, session.Path, request.SuggestedFormat);
                if (destination is null) return;
                var path = Path.GetFullPath(destination.Path);
                if (string.Equals(path, session.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new IOException("请为放映副本选择其他文件名，以保留原稿。");
                var format = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".ppsx" => DocumentFormat.Ppsx,
                    ".ppsm" => DocumentFormat.Ppsm,
                    _ => throw new IOException("请选择 PPSX 或 PPSM 放映文件。")
                };
                var preview = DocumentStore.PreviewFinalPresentation(session, format, snapshot.Revision);
                if (preview.RequiresConfirmation)
                {
                    var confirm = new ContentDialog
                    {
                        Title = "核对放映副本", PrimaryButtonText = "继续发布", CloseButtonText = "取消",
                        Content = new TextBlock
                        {
                            Text = string.Join("\n", preview.Notices.Where(n => n.Impact == CompatibilityImpact.PotentialLoss)
                                .Select(n => n.Message).Distinct().Take(8)), TextWrapping = TextWrapping.Wrap
                        }
                    };
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                }
                if (!ReferenceEquals(session, _owner.Session) || !_owner.TryCommitPendingInput())
                    throw new EditConflictException("演示文稿已切换，请重新发布。");
                await AtomicFile.WriteCheckedAsync(path, destination.Overwrite,
                    (stream, token) => DocumentStore.WriteFinalPresentationAsync(session, stream, format, snapshot.Revision,
                        preview.RequiresConfirmation, null, token),
                    (staged, receipt, token) => AtomicFile.VerifyContentAsync(staged, receipt.ByteLength, receipt.Sha256, token), default);
                _owner.Report?.Invoke($"已发布只读放映副本 · {Path.GetFileName(path)}");
            }
            catch (Exception error) when (error is not OutOfMemoryException) { _owner.Report?.Invoke(error.Message); }
            finally
            {
                _saving = false;
                Publish.Requery();
                Notify(nameof(PublishLabel));
            }
        }
    }

    /// <summary>Opens the default slideshow picker. Hosts can preselect a single format before displaying the picker.</summary>
    public static PresentationPublishDestination? PickFinalCopyDestination(Window window, string? source, DocumentFormat format,
        bool singleFormat = false)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (format is not (DocumentFormat.Ppsx or DocumentFormat.Ppsm)) throw new ArgumentOutOfRangeException(nameof(format));
        const string plain = "PowerPoint 放映文件 (*.ppsx)|*.ppsx";
        const string macros = "启用宏的 PowerPoint 放映文件 (*.ppsm)|*.ppsm";
        bool macro = format == DocumentFormat.Ppsm;
        var folder = Path.GetDirectoryName(source);
        string name = Path.GetFileNameWithoutExtension(source) is { Length: > 0 } stem ? stem : "演示文稿";
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Title = "发布只读放映副本", InitialDirectory = Directory.Exists(folder) ? folder! : "",
            DefaultExt = DocumentStore.Extension(format), AddExtension = !singleFormat,
            Filter = singleFormat ? (macro ? macros : plain) : plain + "|" + macros,
            FileName = name + " - 放映" + (singleFormat ? DocumentStore.Extension(format) : ""),
            FilterIndex = macro && !singleFormat ? 2 : 1
        };
        if (picker.ShowDialog(window) != true) return null;
        string path = picker.FileName;
        if (string.IsNullOrEmpty(Path.GetExtension(path)))
            return new(path + DocumentStore.Extension(format));
        return new(path, File.Exists(path));
    }
}
