using Jalium.Works.Sdk;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _signatureWork = new();
    private PdfSignatureReport? _signatures;
    private PdfSignaturePane? _signaturePane;

    private void AttachSignatures()
    {
        _signaturePane = GetTemplateChild("PART_PdfSignatures") as PdfSignaturePane;
        if (_signaturePane is { } pane)
        {
            pane.Dismissed += CloseSignaturesPane;
            if (_signatures is { } report) pane.ShowReport(report);
            else if (_tools.SignaturesVisible) pane.ShowStatus("正在检查 PDF 签名…");
        }
        else DismissSignatures();
        _tools.SignaturePartChanged();
    }

    private void DetachSignatures()
    {
        if (_signaturePane is { } pane) pane.Dismissed -= CloseSignaturesPane;
        _signaturePane = null;
    }

    private void ResetSignatures()
    {
        DismissSignatures();
        _signatures = null;
        _signaturePane?.ShowStatus("");
    }

    private void CloseSignaturesPane(object? sender, EventArgs e) => DismissSignatures();

    private void DismissSignatures()
    {
        _tools.SignaturesVisible = false;
        _signatureWork.Cancel();
    }

    private void ToggleSignatures()
    {
        if (_tools.SignaturesVisible)
        {
            DismissSignatures();
            return;
        }
        if (_model is not { } model || _signaturePane is not { } pane) return;
        DismissNavigation();
        DismissAnnotations();
        DismissForms();
        DismissContentEdit();
        DismissOcr();
        DismissTextRecovery();
        DismissRedaction();
        _tools.SearchVisible = false;
        _tools.OrganizationVisible = false;
        _tools.SignaturesVisible = true;
        if (_signatures is { } report) pane.ShowReport(report);
        else _ = ValidateSignaturesAsync(model);
    }

    private async Task ValidateSignaturesAsync(ModelPdf model)
    {
        using var request = _signatureWork.Begin();
        if (request is null) return;
        _signaturePane?.ShowStatus("正在检查 PDF 签名…");
        try
        {
            var report = await PdfSignatureValidator.CheckAsync(model, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _signatures = report;
                _signaturePane?.ShowReport(report);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request,
                () => _signaturePane?.ShowStatus("无法检查此 PDF 的签名。")).ConfigureAwait(false);
        }
    }
}
