using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _formRead = new();
    private readonly LatestUiRequest _formWrite = new();
    private PdfFormPane? _formPane;
    private PdfFormReport? _form;
    private ImmutableArray<PdfFormEdit> _formDrafts = [];

    private void AttachForms()
    {
        _formPane = GetTemplateChild("PART_PdfForm") as PdfFormPane;
        if (_formPane is { } pane)
        {
            pane.Dismissed += CloseForms;
            pane.LocationRequested += LocateFormWidget;
            pane.DraftChanged += ChangeFormDraft;
            pane.BrowseCopyRequested += BrowseFormCopy;
            pane.SaveRequested += SaveFormCopy;
            pane.SuggestCopyPath(SuggestPdfCopy(Session?.Path, "已填写", "已填写表单"));
            if (_tools.FormVisible && _form is { } data) pane.ShowForm(data, _formDrafts);
            else if (_tools.FormVisible && _model is { } source) _ = ReadFormAsync(source);
        }
        else DismissForms();
        _tools.FormPartChanged();
    }

    private void DetachForms()
    {
        _formRead.Cancel();
        _formWrite.Cancel();
        if (_formPane is { } pane)
        {
            pane.Dismissed -= CloseForms;
            pane.LocationRequested -= LocateFormWidget;
            pane.DraftChanged -= ChangeFormDraft;
            pane.BrowseCopyRequested -= BrowseFormCopy;
            pane.SaveRequested -= SaveFormCopy;
        }
        _formPane = null;
    }

    private void ResetForms()
    {
        DismissForms();
        _form = null;
        _formDrafts = [];
        _formPane?.ShowForm(null, []);
    }

    private void CloseForms(object? sender, EventArgs e) => DismissForms();

    private void DismissForms()
    {
        if (!_tools.FormVisible) return;
        _tools.FormVisible = false;
        _formRead.Cancel();
        _formWrite.Cancel();
        _formPane?.SetBusy(false);
        SetAnnotationCue(null);
    }

    private void ToggleForms()
    {
        if (_tools.FormVisible)
        {
            DismissForms();
            return;
        }
        if (_formPane is not { } pane || _model is not { } source || _pdf is null) return;
        DismissNavigation();
        DismissSignatures();
        DismissAnnotations();
        DismissContentEdit();
        DismissOcr();
        DismissTextRecovery();
        DismissRedaction();
        _tools.SearchVisible = false;
        _tools.OrganizationVisible = false;
        _tools.FormVisible = true;
        pane.SuggestCopyPath(SuggestPdfCopy(Session?.Path, "已填写", "已填写表单"));
        if (_form is { } data) pane.ShowForm(data, _formDrafts);
        else _ = ReadFormAsync(source);
    }

    private void LocateFormWidget(object? sender, PdfFormWidget? widget)
    {
        SetAnnotationCue(widget?.Bounds);
        if (widget is { } target)
            VisitDestination(this, new PdfPageDestination(target.PageNumber, Math.Max(0, target.Bounds.Left - .05),
                Math.Max(0, target.Bounds.Top - .1)));
    }

    private void ChangeFormDraft(object? sender, ImmutableArray<PdfFormEdit> edits) => _formDrafts = edits;

    private async Task ReadFormAsync(ModelPdf source)
    {
        using var request = _formRead.Begin();
        if (request is null) return;
        _formPane?.ShowStatus("正在读取 PDF 表单…");
        try
        {
            var form = await PdfFormFile.ReadAsync(source, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _form = form;
                _formPane?.ShowForm(form, _formDrafts);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () => _formPane?.ShowStatus(error.Message)).ConfigureAwait(false);
        }
    }

    private static string SuggestPdfCopy(string? sourcePath, string suffix, string defaultName)
    {
        string? sourceName = Path.GetFileNameWithoutExtension(sourcePath);
        string suggestedName = string.IsNullOrWhiteSpace(sourceName) ? $"{defaultName}.pdf" : $"{sourceName}（{suffix}）.pdf";
        string? folder = sourcePath is not null ? Path.GetDirectoryName(sourcePath) : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return string.IsNullOrWhiteSpace(folder) ? suggestedName : Path.Combine(folder, suggestedName);
    }

    private static string RequireNewPdfCopyPath(string requestedPath, string? sourcePath)
    {
        string destination = requestedPath.Trim();
        if (!Path.IsPathFullyQualified(destination) || !Path.GetExtension(destination).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请输入扩展名为 .pdf 的完整保存路径。");
        string path = Path.GetFullPath(destination);
        if (string.Equals(path, sourcePath, StringComparison.OrdinalIgnoreCase) || File.Exists(path))
            throw new IOException("此文件已存在。请选择新的文件名保存副本。");
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            throw new DirectoryNotFoundException("请选择存在的保存文件夹。");
        return path;
    }

    private void BrowseFormCopy(object? sender, EventArgs e)
    {
        if (sender is not PdfFormPane pane || !ReferenceEquals(_formPane, pane) || Window.GetWindow(this) is not { } window)
            return;
        try
        {
            if (ChoosePdfCopyPath(window, Session?.Path, "选择表单副本的位置") is { } path)
                pane.SetCopyPath(path);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { pane.ShowStatus(error.Message); }
    }

    private void SaveFormCopy(object? sender, PdfFormPane.CopyRequest copy)
    {
        if (sender is PdfFormPane pane && ReferenceEquals(_formPane, pane) && _model is { } source && !IsProtected)
            _ = SaveFormCopyAsync(pane, source, copy);
    }

    private async Task SaveFormCopyAsync(PdfFormPane pane, ModelPdf source, PdfFormPane.CopyRequest copy)
    {
        using var request = _formWrite.Begin();
        if (request is null) return;
        pane.SetBusy(true);
        try
        {
            string path = RequireNewPdfCopyPath(copy.Destination, Session?.Path);
            pane.ShowStatus("正在校验字段并生成外观…");
            var updated = await PdfFormFile.FillAsync(source, copy.Edits, request.Token).ConfigureAwait(false);
            await AtomicFile.WriteAsync(path, updated.Bytes.AsMemory(), overwrite: false, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _formDrafts = [];
                pane.ShowForm(_form, []);
                pane.ShowStatus("已保存表单副本。");
                Report?.Invoke("已保存表单副本。");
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
        private bool _formVisible;
        public WorksCommand FormCommand { get; }
        public Visibility FormButtonVisibility => UiState.Visible(_owner._formPane is not null);
        public Visibility FormVisibility => UiState.Visible(_formVisible);
        internal bool FormVisible
        {
            get => _formVisible;
            set { if (Set(ref _formVisible, value)) Notify(nameof(FormVisibility)); }
        }
        internal void FormPartChanged()
        {
            Notify(nameof(FormButtonVisibility));
            FormCommand.Requery();
        }
    }
}
