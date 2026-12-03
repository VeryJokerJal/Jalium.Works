using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class SharedReviewWorkspace
{
    private PdfReader? _pdfReader;
    private RemotePdfReviewPlacement? _pdfMark;
    private int _pdfMarkupIndex;
    private bool _pdfArmed;

    public string[] PdfMarkupKinds { get; } = ["便笺", "高亮", "下划线", "手绘", "图章"];
    public int PdfMarkupIndex
    {
        get => _pdfMarkupIndex;
        set
        {
            if ((uint)value < PdfMarkupKinds.Length && Set(ref _pdfMarkupIndex, value))
                ResetPdfMark();
        }
    }
    public Visibility PdfComposerVisibility => UiState.Visible(IsPdf && EffectiveThread is null && _page.Target?.CanPost == true);
    public Visibility PdfClearVisibility => UiState.Visible(_pdfArmed || _pdfMark is not null);
    public string PdfMarkLabel => _pdfArmed
        ? PdfMarkupIndex is 0 or 4 ? "在预览页单击放置" : "在预览页拖动画出标记"
        : _pdfMark is { } mark ? $"第 {mark.PageNumber} 页 · {PdfMarkupKinds[(int)mark.Kind]}" : "";
    public WorksCommand PlacePdfMark { get; }
    public WorksCommand ClearPdfMark { get; }

    private bool IsPdf => _kind == DocumentKind.Pdf;

    internal void AttachPdf(PdfReader reader)
    {
        if (!IsPdf) return;
        if (_pdfReader is { } previous) previous.ReviewPageChanged -= OnPdfPageChanged;
        _pdfReader = reader;
        reader.ReviewPageChanged += OnPdfPageChanged;
        if (_page.Target?.PdfPageNumber is { } page) reader.SelectReviewPage(page);
        Requery();
    }

    private bool CanComposePost()
    {
        bool hasText = !string.IsNullOrWhiteSpace(Body);
        if (!IsPdf || EffectiveThread.HasValue) return hasText;
        if (_pdfArmed) return false;
        return PdfMarkupIndex == 0 ? hasText : _pdfMark is not null;
    }

    private RemotePdfReviewPlacement RequestPdfPlacement(int page) =>
        EffectiveThread.HasValue ? new(page) : _pdfMark ?? new(page);

    private void BeginPdfMark()
    {
        if (_pdfReader is not { } reader || _page.Target?.PdfPageNumber is not { } page) return;
        if (!reader.BeginReviewPlacement(page, (PdfAnnotationKind)PdfMarkupIndex, draft =>
        {
            _pdfArmed = false;
            if (_page.Target?.PdfPageNumber != page || _disposed) return;
            var bounds = draft.Bounds;
            _pdfMark = new(page, (RemotePdfReviewKind)draft.Kind, new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom))
            {
                Stroke = draft.Stroke.IsDefaultOrEmpty ? [] : [.. draft.Stroke.Select(point => new RemotePdfReviewPoint(point.X, point.Y))]
            };
            Status = "";
            RefreshPdfSelection();
        }, () => Status = "请在页面上绘制可见的区域或笔迹。"))
        {
            Status = "请等待 PDF 页面完成加载。";
            return;
        }
        _pdfMark = null;
        _pdfArmed = true;
        Status = "";
        RefreshPdfSelection();
    }

    private void ResetPdfMark()
    {
        if (!IsPdf) return;
        _pdfArmed = false;
        _pdfMark = null;
        _pdfReader?.ClearReviewCue();
        RefreshPdfSelection();
    }

    private void RefreshPdfSelection()
    {
        Notify(nameof(PdfMarkLabel));
        Notify(nameof(PdfClearVisibility));
        Requery();
    }

    private void OnPdfPageChanged(int page)
    {
        if (!_busy && !_disposed && _pending is null && page != _page.Position)
            _ = RunAsync(token => ReadAsync(page, null, 0, token));
    }

    private void LocatePdfMark(RemoteReviewPage page, RemoteReviewMessage message)
    {
        if (page.Target?.PdfPageNumber is not { } number || message.PdfMarkup is not { } mark) return;
        ResetPdfMark();
        var bounds = mark.Bounds;
        _pdfReader?.LocateReviewMark(number, new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
    }

    private string ReviewLabel(RemoteReviewMessage message) => message.IsReply ? "回复" :
        message.PdfMarkup is { } mark && (uint)mark.Kind < PdfMarkupKinds.Length ? PdfMarkupKinds[(int)mark.Kind] : "批注";
}
