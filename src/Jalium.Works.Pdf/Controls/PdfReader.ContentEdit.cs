using System.Runtime.InteropServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _contentRead = new();
    private readonly LatestUiRequest _contentWrite = new();
    private PdfContentEditPane? _contentPane;
    private int _contentPage;

    private void AttachContentEdit()
    {
        _contentPane = GetTemplateChild("PART_PdfContentEdit") as PdfContentEditPane;
        if (_contentPane is { } pane)
        {
            pane.Dismissed += CloseContentEdit;
            pane.SelectionChanged += LocateContentRegion;
            pane.BrowseCopyRequested += BrowseContentCopy;
            pane.BrowseImageRequested += BrowseContentImage;
            pane.SaveRequested += SaveContentCopy;
            pane.SetCopyPath(SuggestPdfCopy(Session?.Path, "内容已编辑", "编辑后的 PDF"));
            RefreshContentEdit();
        }
        else DismissContentEdit();
        _tools.ContentPartChanged();
    }

    private void DetachContentEdit()
    {
        DismissContentEdit();
        if (_contentPane is { } pane)
        {
            pane.Dismissed -= CloseContentEdit;
            pane.SelectionChanged -= LocateContentRegion;
            pane.BrowseCopyRequested -= BrowseContentCopy;
            pane.BrowseImageRequested -= BrowseContentImage;
            pane.SaveRequested -= SaveContentCopy;
        }
        _contentPane = null;
    }

    private void CloseContentEdit(object? sender, EventArgs e) => DismissContentEdit();

    private void DismissContentEdit()
    {
        if (!_tools.ContentVisible) return;
        _tools.ContentVisible = false;
        _contentPage = 0;
        _contentRead.Cancel();
        _contentWrite.Cancel();
        _contentPane?.SetBusy(false);
        SetAnnotationCue(null);
    }

    private void ToggleContentEdit()
    {
        if (_tools.ContentVisible)
        {
            DismissContentEdit();
            return;
        }
        if (_pdf is null || IsProtected || _contentPane is not { } pane) return;
        DismissNavigation();
        DismissSignatures();
        DismissAnnotations();
        DismissForms();
        DismissOcr();
        DismissTextRecovery();
        DismissRedaction();
        _tools.SearchVisible = false;
        _tools.OrganizationVisible = false;
        _tools.ContentVisible = true;
        pane.SetCopyPath(SuggestPdfCopy(Session?.Path, "内容已编辑", "编辑后的 PDF"));
        RefreshContentEdit();
    }

    private void RefreshContentEdit()
    {
        if (!_tools.ContentVisible || _model is not { } source || _contentPane is not { } pane || _contentPage == _page + 1) return;
        _contentPage = _page + 1;
        _contentWrite.Cancel();
        pane.SetBusy(false);
        _ = ReadContentEditAsync(pane, source, _contentPage);
    }

    private async Task ReadContentEditAsync(PdfContentEditPane pane, ModelPdf source, int pageNumber)
    {
        using var request = _contentRead.Begin();
        if (request is null) return;
        pane.ShowPage(pageNumber, null, "正在查找页面对象…");
        try
        {
            var report = await PdfPageContentEdit.ReadAsync(source, pageNumber, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () => pane.ShowPage(pageNumber, report,
                report.Regions.IsEmpty ? "此页没有支持局部替换的文字或图片。" : "请选择要替换的对象。")).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () => pane.ShowPage(pageNumber, null, error.Message)).ConfigureAwait(false);
        }
    }

    private void LocateContentRegion(object? sender, PdfContentRegion? region)
    {
        SetAnnotationCue(region?.Bounds);
        if (region is { } selected)
            VisitDestination(this, new PdfPageDestination(_contentPage, Math.Max(0, selected.Bounds.Left - .08),
                Math.Max(0, selected.Bounds.Top - .12)));
    }

    private void BrowseContentImage(object? sender, EventArgs e)
    {
        if (sender is not PdfContentEditPane pane || Window.GetWindow(this) is not { } window) return;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择 PDF 替换图片", Filter = "PNG 或 JPEG 图片|*.png;*.jpg;*.jpeg" };
            if (dialog.ShowDialog(window) == true) pane.SetImagePath(dialog.FileName);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { pane.SetStatus(error.Message); }
    }

    private void BrowseContentCopy(object? sender, EventArgs e)
    {
        if (sender is not PdfContentEditPane pane || Window.GetWindow(this) is not { } window) return;
        try
        {
            if (ChoosePdfCopyPath(window, Session?.Path, "选择编辑后 PDF 副本的位置") is { } path) pane.SetCopyPath(path);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { pane.SetStatus(error.Message); }
    }

    private void SaveContentCopy(object? sender, PdfContentEditPane.CopyRequest copy)
    {
        if (sender is PdfContentEditPane pane && ReferenceEquals(_contentPane, pane) && !IsProtected &&
            _tools.ContentVisible && _model is { } source && _contentPage > 0)
            _ = SaveContentCopyAsync(pane, source, _contentPage, copy);
    }

    private async Task SaveContentCopyAsync(PdfContentEditPane pane, ModelPdf source, int pageNumber, PdfContentEditPane.CopyRequest copy)
    {
        using var request = _contentWrite.Begin();
        if (request is null) return;
        pane.SetBusy(true);
        pane.SetStatus("正在替换页面内容并校验副本…");
        try
        {
            string path = RequireNewPdfCopyPath(copy.Destination, Session?.Path);
            PdfContentReplacement edit = new(pageNumber, copy.Region.Number, copy.Text);
            if (copy.Region.Kind == PdfContentKind.Image)
            {
                await using var input = new FileStream(copy.ImagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                if (input.Length is < 1 or > PdfPageContentEdit.MaximumEncodedImage) throw new IOException("替换图片超过编辑预算或为空。");
                var bytes = new byte[(int)input.Length];
                await input.ReadExactlyAsync(bytes, request.Token).ConfigureAwait(false);
                edit = new(pageNumber, copy.Region.Number, EncodedImage: ImmutableCollectionsMarshal.AsImmutableArray(bytes));
            }
            var result = await PdfPageContentEdit.WriteAsync(source, edit, request.Token).ConfigureAwait(false);
            await AtomicFile.WriteAsync(path, result.Bytes.AsMemory(), overwrite: false, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                pane.SetStatus("已保存编辑后的 PDF 副本。");
                Report?.Invoke("已保存编辑后的 PDF 副本。");
                PageCopySaved?.Invoke(this, path);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () => pane.SetStatus(error.Message)).ConfigureAwait(false);
        }
        finally { await UiState.PublishAsync(Dispatcher, request, () => pane.SetBusy(false)).ConfigureAwait(false); }
    }

    private sealed partial class ReaderTools
    {
        private bool _contentVisible;
        public WorksCommand ContentEditCommand { get; }
        public Visibility ContentButtonVisibility => UiState.Visible(_owner._contentPane is not null);
        public Visibility ContentVisibility => UiState.Visible(_contentVisible);
        internal bool ContentVisible
        {
            get => _contentVisible;
            set { if (Set(ref _contentVisible, value)) Notify(nameof(ContentVisibility)); }
        }

        internal void ContentPartChanged()
        {
            Notify(nameof(ContentButtonVisibility));
            ContentEditCommand.Requery();
        }
    }
}
