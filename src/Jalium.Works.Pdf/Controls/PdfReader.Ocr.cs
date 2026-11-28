using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _ocrRead = new();
    private readonly LatestUiRequest _ocrWrite = new();
    private readonly Dictionary<int, PdfOcrPage> _ocrPages = [];
    private ImmutableArray<PdfOcrLanguage> _ocrLanguages = default;
    private PdfOcrPane? _ocrPane;
    private int _ocrPage;
    private bool _ocrSearchCue;

    private void AttachOcr()
    {
        _ocrPane = GetTemplateChild("PART_PdfOcr") as PdfOcrPane;
        if (_ocrPane is { } pane)
        {
            pane.Dismissed += CloseOcr;
            pane.ScanRequested += RecognizeOcr;
            pane.LocationRequested += LocateOcr;
            pane.Corrected += CorrectOcr;
            pane.BrowseCopyRequested += BrowseOcrCopy;
            pane.WriteCopyRequested += WriteOcrCopy;
            if (_tools.OcrVisible)
            {
                pane.SetLanguages(_ocrLanguages.IsDefault ? [] : _ocrLanguages);
                pane.ConfigureCopy(!IsProtected, SuggestPdfCopy(Session?.Path, "可搜索", "可搜索副本"));
                RefreshOcr();
            }
        }
        else DismissOcr();
        _tools.OcrPartChanged();
    }

    private void DetachOcr()
    {
        _ocrRead.Cancel();
        _ocrWrite.Cancel();
        if (_ocrPane is { } pane)
        {
            pane.Dismissed -= CloseOcr;
            pane.ScanRequested -= RecognizeOcr;
            pane.LocationRequested -= LocateOcr;
            pane.Corrected -= CorrectOcr;
            pane.BrowseCopyRequested -= BrowseOcrCopy;
            pane.WriteCopyRequested -= WriteOcrCopy;
        }
        _ocrPane = null;
        _ocrPage = 0;
    }

    private void ResetOcr()
    {
        DismissOcr();
        ClearOcrSearchCue();
        _ocrPages.Clear();
        _ocrPane?.ShowPage(0, null);
    }

    private void CloseOcr(object? sender, EventArgs e) => DismissOcr();

    private void DismissOcr()
    {
        if (!_tools.OcrVisible) return;
        _tools.OcrVisible = false;
        _ocrRead.Cancel();
        _ocrWrite.Cancel();
        _ocrPane?.CloseCopy();
        _ocrPage = 0;
        SetAnnotationCue(null);
    }

    private void ToggleOcr()
    {
#if WINDOWS
        if (_tools.OcrVisible)
        {
            DismissOcr();
            return;
        }
        if (_pdf is null || !MayExtract || _ocrPane is not { } pane) return;
        DismissNavigation();
        DismissSignatures();
        DismissAnnotations();
        DismissForms();
        DismissContentEdit();
        DismissTextRecovery();
        DismissRedaction();
        _tools.OrganizationVisible = false;
        _tools.SearchVisible = false;
        _tools.OcrVisible = true;
        try
        {
            if (_ocrLanguages.IsDefault)
                _ocrLanguages = WindowsPdfOcr.GetLanguages();
            pane.SetLanguages(_ocrLanguages);
            pane.ConfigureCopy(!IsProtected, SuggestPdfCopy(Session?.Path, "可搜索", "可搜索副本"));
            RefreshOcr();
        }
        catch (Exception error) when (error is COMException or PlatformNotSupportedException)
        {
            pane.SetLanguages([]);
            pane.ShowStatus("当前 Windows 系统的文字识别组件不可用。");
        }
#endif
    }

    private void RefreshOcr()
    {
        int page = CurrentPageNumber;
        if (!_tools.OcrVisible || !MayExtract || _ocrPane is not { } pane || _ocrPage == page) return;
        _ocrRead.Cancel();
        _ocrWrite.Cancel();
        _ocrPage = page;
        SetAnnotationCue(null);
        pane.ShowPage(page, _ocrPages.GetValueOrDefault(page));
    }

    private void LocateOcr(object? sender, PdfAnnotationBox? bounds)
    {
        if (!_tools.OcrVisible || !MayExtract) return;
        SetAnnotationCue(bounds);
        if (bounds is { } box)
            VisitDestination(this, new PdfPageDestination(_ocrPage, Math.Max(0, box.Left - .04), Math.Max(0, box.Top - .08)));
    }

    private void LocateOcrSearchMatch(int page, PdfAnnotationBox bounds)
    {
        if (!MayExtract) return;
        VisitDestination(this, new PdfPageDestination(page, Math.Max(0, bounds.Left - .04), Math.Max(0, bounds.Top - .08)));
        _ocrSearchCue = true;
        SetAnnotationCue(bounds);
    }

    private void ClearOcrSearchCue()
    {
        if (!_ocrSearchCue) return;
        _ocrSearchCue = false;
        SetAnnotationCue(null);
    }

    private void CorrectOcr(object? sender, PdfOcrPage corrected)
    {
        if (_tools.OcrVisible && MayExtract && corrected.PageNumber == _ocrPage)
            _ocrPages[corrected.PageNumber] = corrected;
    }

    private void RecognizeOcr(object? sender, PdfOcrPane.OcrRequest input)
    {
#if WINDOWS
        if (sender is not PdfOcrPane pane || !ReferenceEquals(pane, _ocrPane) || _pdf is not { } pages || _model is not { } source ||
            !MayExtract || !_tools.OcrVisible || input.PageNumber != _ocrPage) return;
        if (_ocrPages.Count >= 64 && !_ocrPages.ContainsKey(input.PageNumber))
        {
            pane.ShowStatus("本次查看已保留 64 页识别结果。");
            return;
        }
        _ = RecognizeOcrAsync(pane, pages, source, input);
#endif
    }

#if WINDOWS
    private async Task RecognizeOcrAsync(PdfOcrPane pane, FixedPdfPages pages, ModelPdf source, PdfOcrPane.OcrRequest input)
    {
        using var request = _ocrRead.Begin();
        if (request is null) return;
        pane.SetBusy(true);
        pane.ShowStatus("正在识别扫描文字…");
        try
        {
            var result = await WindowsPdfOcr.RecognizeAsync(pages, input.PageNumber, input.LanguageTag, input.Rotation, request.Token)
                .ConfigureAwait(false);
            result = result with { SourceSha256 = PdfOcrLayer.Fingerprint(source.Bytes) };
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _ocrPages[input.PageNumber] = result;
                pane.ShowPage(input.PageNumber, result);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                pane.SetBusy(false);
                pane.ShowStatus("无法识别当前页。请检查识别语言或换一页重试。");
                Report?.Invoke(error.Message);
            }).ConfigureAwait(false);
        }
    }
#endif

    private void BrowseOcrCopy(object? sender, EventArgs e)
    {
        if (sender is not PdfOcrPane pane || !ReferenceEquals(_ocrPane, pane) || IsProtected || Window.GetWindow(this) is not { } window)
            return;
        try
        {
            if (ChoosePdfCopyPath(window, Session?.Path, "选择可搜索副本的位置") is { } path)
                pane.SetCopyPath(path);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { pane.ShowStatus(error.Message); }
    }

    private void WriteOcrCopy(object? sender, PdfOcrPane.CopyRequest copy)
    {
        if (sender is not PdfOcrPane pane || !ReferenceEquals(_ocrPane, pane) || _model is not { } source ||
            !MayExtract || IsProtected || !_tools.OcrVisible || copy.PageNumber != _ocrPage) return;
        var pages = _ocrPages.Values.Where(page => (copy.IncludeOtherPages || page.PageNumber == copy.PageNumber) &&
            page.Lines.Any(line => !string.IsNullOrWhiteSpace(line.Text))).ToImmutableArray();
        if (pages.IsEmpty) return;
        _ = WriteOcrCopyAsync(pane, source, copy.Destination, pages);
    }

    private async Task WriteOcrCopyAsync(PdfOcrPane pane, ModelPdf source, string destination, ImmutableArray<PdfOcrPage> pages)
    {
        using var request = _ocrWrite.Begin();
        if (request is null) return;
        pane.SetBusy(true);
        try
        {
            string path = RequireNewPdfCopyPath(destination, Session?.Path);
            pane.ShowStatus($"正在将 {pages.Length} 页识别文字写入副本…");
            var copy = await PdfOcrLayer.WriteAsync(source, pages, request.Token).ConfigureAwait(false);
            await AtomicFile.WriteAsync(path, copy.Bytes.AsMemory(), overwrite: false, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                pane.CloseCopy();
                pane.ShowStatus("已保存可搜索 PDF 副本。");
                Report?.Invoke("已保存可搜索 PDF 副本。");
                PageCopySaved?.Invoke(this, path);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () => pane.ShowStatus(error.Message)).ConfigureAwait(false);
        }
        finally
        {
            await UiState.PublishAsync(Dispatcher, request, () => pane.SetBusy(false)).ConfigureAwait(false);
        }
    }

    private sealed partial class ReaderTools
    {
        private bool _ocrVisible;
        internal bool OcrVisible
        {
            get => _ocrVisible;
            set { if (Set(ref _ocrVisible, value)) Notify(nameof(OcrVisibility)); }
        }

        public Visibility OcrVisibility => UiState.Visible(_ocrVisible);
        public Visibility OcrButtonVisibility => UiState.Visible(OperatingSystem.IsWindows() && _owner._ocrPane is not null);
        public WorksCommand OcrCommand { get; }
        internal void OcrPartChanged()
        {
            Notify(nameof(OcrButtonVisibility));
            OcrCommand.Requery();
        }
    }
}
