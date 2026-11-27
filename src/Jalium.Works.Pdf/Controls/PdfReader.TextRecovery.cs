using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _textRecoveryWork = new();

    private void FocusTextRecoveryRange()
    {
        if (GetTemplateChild("PART_PdfRecoveryFirst") is Jalium.UI.Controls.TextBox field)
        {
            field.Focus();
            field.SelectAll();
        }
    }

    public static readonly DependencyProperty IsTextRecoveryEnabledProperty = DependencyProperty.Register(
        nameof(IsTextRecoveryEnabled), typeof(bool), typeof(PdfReader), new PropertyMetadata(true,
            (owner, _) => ((PdfReader)owner).UpdateTextRecoveryAvailability()));

    public bool IsTextRecoveryEnabled
    {
        get => (bool)GetValue(IsTextRecoveryEnabledProperty)!;
        set => SetValue(IsTextRecoveryEnabledProperty, value);
    }

    /// <summary>Raised after an independent editable Word copy is written.</summary>
    public event EventHandler<string>? TextCopySaved;

    private void UpdateTextRecoveryAvailability()
    {
        if (!IsTextRecoveryEnabled) DismissTextRecovery();
        _tools.RefreshTextRecoveryAvailability();
    }

    private void ToggleTextRecovery()
    {
        if (_tools.IsTextRecoveryVisible)
        {
            DismissTextRecovery();
            return;
        }
        if (!IsTextRecoveryEnabled || _access is not { Info.MayExtract: true } access || _pdf is null) return;
        _tools.SearchVisible = false;
        _tools.OrganizationVisible = false;
        DismissNavigation();
        DismissSignatures();
        DismissAnnotations();
        DismissForms();
        DismissContentEdit();
        DismissOcr();
        DismissRedaction();
        _tools.BeginTextRecovery(access.Info.PageCount, Session?.Path);
        FocusTextRecoveryRange();
    }

    private void DismissTextRecovery()
    {
        if (!_tools.IsTextRecoveryVisible) return;
        _textRecoveryWork.Cancel();
        _tools.IsTextRecoveryVisible = false;
        _tools.EndTextRecovery();
    }

    private async Task PreviewTextRecoveryAsync()
    {
        if (!_tools.IsTextRecoveryVisible || _access is not { Info.MayExtract: true } access) return;
        if (!int.TryParse(_tools.TextRecoveryFirst, NumberStyles.None, CultureInfo.InvariantCulture, out int first)
            || !int.TryParse(_tools.TextRecoveryLast, NumberStyles.None, CultureInfo.InvariantCulture, out int last)
            || first < 1 || last < first || last > access.Info.PageCount
            || last - first + 1 > DocumentOutput.MaximumPdfTextRecoveryPages)
        {
            _tools.TextRecoveryStatus =
                $"使用 1 至 {access.Info.PageCount} 的页码，单次最多 {DocumentOutput.MaximumPdfTextRecoveryPages} 页。";
            return;
        }

        using var request = _textRecoveryWork.Begin();
        if (request is null) return;
        _tools.SetTextRecoveryBusy(true);
        _tools.SetTextRecoveryResult(null);
        _tools.TextRecoveryStatus = "正在读取文字层…";
        try
        {
            var result = await access.RecoverTextAsync(new(first, last), cancellationToken: request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () => _tools.SetTextRecoveryResult(result)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () => _tools.TextRecoveryStatus = error.Message).ConfigureAwait(false);
        }
        finally
        {
            await UiState.PublishAsync(Dispatcher, request, () => _tools.SetTextRecoveryBusy(false)).ConfigureAwait(false);
        }
    }

    private void ChooseTextRecoveryPath()
    {
        if (!_tools.CanSaveTextRecovery || Window.GetWindow(this) is not { } window) return;
        var dialog = new SaveFileDialog
        {
            Title = "指定可编辑副本的位置",
            Filter = "Word 文档 (*.docx)|*.docx",
            DefaultExt = ".docx",
            InitialDirectory = Path.GetDirectoryName(Session?.Path) ?? ""
        };
        try
        {
            if (dialog.ShowDialog(window) == true && _tools.CanSaveTextRecovery)
                _tools.TextRecoveryPath = Path.GetFullPath(dialog.FileName);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _tools.TextRecoveryStatus = error.Message;
        }
    }

    private async Task SaveTextRecoveryAsync()
    {
        if (!_tools.CanSaveTextRecovery || _tools.TextRecoveryResult?.Document is not { } document) return;
        using var request = _textRecoveryWork.Begin();
        if (request is null) return;
        _tools.SetTextRecoveryBusy(true);
        _tools.TextRecoveryStatus = "正在写入 Word 副本…";
        try
        {
            string input = _tools.TextRecoveryPath.Trim();
            if (!Path.IsPathFullyQualified(input) ||
                !string.Equals(Path.GetExtension(input), ".docx", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("输入一个完整的 .docx 文件路径。");
            string path = Path.GetFullPath(input);
            await DocumentStore.SaveAsync(DocumentSession.FromDocument(document), path,
                new SaveOptions(AllowLoss: false, Overwrite: false), request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _tools.TextRecoveryStatus = "已保存可编辑的 Word 副本。";
                Report?.Invoke(_tools.TextRecoveryStatus);
                TextCopySaved?.Invoke(this, path);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () => _tools.TextRecoveryStatus = error.Message).ConfigureAwait(false);
        }
        finally
        {
            await UiState.PublishAsync(Dispatcher, request, () => _tools.SetTextRecoveryBusy(false)).ConfigureAwait(false);
        }
    }

    private sealed partial class ReaderTools
    {
        private bool _textRecoveryVisible, _textRecoveryBusy;
        private string _textRecoveryFirst = "1", _textRecoveryLast = "1", _textRecoveryPath = "", _textRecoveryStatus = "";
        internal PdfTextRecoveryResult? TextRecoveryResult { get; private set; }
        public WorksCommand TextRecoveryCommand { get; }
        public WorksCommand CloseTextRecoveryCommand { get; }
        public WorksCommand PreviewTextRecoveryCommand { get; }
        public WorksCommand ChooseTextRecoveryPathCommand { get; }
        public WorksCommand SaveTextRecoveryCommand { get; }
        public Visibility TextRecoveryButtonVisibility => UiState.Visible(_owner.IsTextRecoveryEnabled);
        public Visibility TextRecoveryVisibility => UiState.Visible(_textRecoveryVisible);
        public Visibility TextRecoveryReviewVisibility => UiState.Visible(TextRecoveryResult is not null);
        public Visibility TextRecoverySaveVisibility => UiState.Visible(TextRecoveryResult?.Document is not null);
        public bool TextRecoveryInputsEnabled => !_textRecoveryBusy;
        internal bool CanSaveTextRecovery => _textRecoveryVisible && !_textRecoveryBusy && _owner.MayExtract
            && TextRecoveryResult?.Document is not null;
        internal bool IsTextRecoveryVisible
        {
            get => _textRecoveryVisible;
            set { if (Set(ref _textRecoveryVisible, value)) Notify(nameof(TextRecoveryVisibility)); }
        }
        public string TextRecoveryFirst
        {
            get => _textRecoveryFirst;
            set { if (Set(ref _textRecoveryFirst, value)) ClearTextRecoveryPreview(); }
        }
        public string TextRecoveryLast
        {
            get => _textRecoveryLast;
            set { if (Set(ref _textRecoveryLast, value)) ClearTextRecoveryPreview(); }
        }
        public string TextRecoveryPath { get => _textRecoveryPath; set => Set(ref _textRecoveryPath, value); }
        public string TextRecoveryStatus
        {
            get => _textRecoveryStatus;
            set { if (Set(ref _textRecoveryStatus, value)) Notify(nameof(TextRecoveryStatusVisibility)); }
        }
        public Visibility TextRecoveryStatusVisibility => UiState.Visible(_textRecoveryStatus.Length > 0);
        public string TextRecoverySummary => TextRecoveryResult is { } result
            ? $"{result.Pages.Length} 页 · {result.Pages.Sum(page => page.ParagraphCount)} 个段落" : "";
        public string TextRecoveryReport => TextRecoveryResult is { } result
            ? string.Join("\n", result.Notices.Skip(1).Select(notice => notice.Location.Replace("/pages/", "第 ") + " 页  " + notice.Message))
            : "";
        public Visibility TextRecoveryReportVisibility => UiState.Visible(TextRecoveryResult?.Notices.Length > 1);
        public string TextRecoverySample
        {
            get
            {
                if (TextRecoveryResult?.Document is not { } document) return "";
                var sample = string.Join("\n\n", document.Paragraphs.Where(paragraph => !string.IsNullOrWhiteSpace(paragraph.Text))
                    .Take(3).Select(paragraph => paragraph.Text));
                if (sample.Length <= 480) return sample;
                int stop = char.IsHighSurrogate(sample[479]) ? 479 : 480;
                return sample[..stop] + "…";
            }
        }

        internal void RefreshTextRecoveryAvailability()
        {
            Notify(nameof(TextRecoveryButtonVisibility));
            TextRecoveryCommand.Requery();
        }

        internal void BeginTextRecovery(int pages, string? sourcePath)
        {
            TextRecoveryFirst = "1";
            TextRecoveryLast = Math.Min(pages, DocumentOutput.MaximumPdfTextRecoveryPages).ToString(CultureInfo.InvariantCulture);
            TextRecoveryPath = sourcePath is null ? "" : Path.Combine(Path.GetDirectoryName(sourcePath) ?? "",
                Path.GetFileNameWithoutExtension(sourcePath) + " - 可编辑.docx");
            IsTextRecoveryVisible = true;
            SetTextRecoveryBusy(false);
        }

        internal void EndTextRecovery()
        {
            ClearTextRecoveryPreview();
            SetTextRecoveryBusy(false);
        }

        private void ClearTextRecoveryPreview()
        {
            SetTextRecoveryResult(null);
            TextRecoveryStatus = "";
        }

        internal void SetTextRecoveryResult(PdfTextRecoveryResult? result)
        {
            TextRecoveryResult = result;
            Notify(nameof(TextRecoveryReviewVisibility));
            Notify(nameof(TextRecoverySaveVisibility));
            Notify(nameof(TextRecoverySummary));
            Notify(nameof(TextRecoveryReport));
            Notify(nameof(TextRecoveryReportVisibility));
            Notify(nameof(TextRecoverySample));
            if (result is not null)
                TextRecoveryStatus = result.Document is null ? "所选页没有可恢复的文字。" : "";
            ChooseTextRecoveryPathCommand.Requery();
            SaveTextRecoveryCommand.Requery();
        }

        internal void SetTextRecoveryBusy(bool busy)
        {
            _textRecoveryBusy = busy;
            Notify(nameof(TextRecoveryInputsEnabled));
            PreviewTextRecoveryCommand.Requery();
            ChooseTextRecoveryPathCommand.Requery();
            SaveTextRecoveryCommand.Requery();
        }
    }
}
