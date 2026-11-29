using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _navigationWork = new();
    private PdfNavigation? _navigation;
    private PdfNavigationPane? _navigationPane;
    private Image? _pageImage;
    private PdfPageDestination? _pendingDestination;

    private void AttachNavigation()
    {
        _navigationPane = GetTemplateChild("PART_PdfNavigation") as PdfNavigationPane;
        _pageImage = GetTemplateChild("PART_PdfImage") as Image;
        if (_navigationPane is { } pane)
        {
            pane.Dismissed += CloseNavigationPane;
            pane.DestinationRequested += VisitDestination;
            pane.SetActivePage(_page + 1);
            if (_navigation is { } data) pane.ShowNavigation(data);
            else if (_tools.NavigationVisible) pane.ShowStatus("正在读取 PDF 导航…");
        }
        else
        {
            DismissNavigation();
        }
        _tools.NavigationPartChanged();
    }

    private void DetachNavigation()
    {
        if (_navigationPane is { } pane)
        {
            pane.Dismissed -= CloseNavigationPane;
            pane.DestinationRequested -= VisitDestination;
        }
        _navigationPane = null;
        _pageImage = null;
    }

    private void ResetNavigation()
    {
        DismissNavigation();
        _navigation = null;
        _pendingDestination = null;
        _navigationPane?.ShowStatus("");
    }

    private void CloseNavigationPane(object? sender, EventArgs e) => DismissNavigation();

    private void DismissNavigation()
    {
        _tools.NavigationVisible = false;
        _navigationWork.Cancel();
    }

    private void ToggleNavigation()
    {
        if (_tools.NavigationVisible)
        {
            DismissNavigation();
            return;
        }
        if (_model is not { } model || _navigationPane is not { } pane) return;
        DismissSignatures();
        DismissAnnotations();
        DismissForms();
        DismissContentEdit();
        DismissOcr();
        DismissTextRecovery();
        DismissRedaction();
        _tools.SearchVisible = false;
        _tools.OrganizationVisible = false;
        _tools.NavigationVisible = true;
        if (_navigation is { } data) pane.ShowNavigation(data);
        else _ = ReadNavigationAsync(model);
    }

    private async Task ReadNavigationAsync(ModelPdf model)
    {
        using var request = _navigationWork.Begin();
        if (request is null) return;
        _navigationPane?.ShowStatus("正在读取 PDF 导航…");
        try
        {
            var data = await PdfNavigationReader.ReadAsync(model, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _navigation = data;
                _navigationPane?.ShowNavigation(data);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request,
                () => _navigationPane?.ShowStatus("无法读取此 PDF 的导航结构。")).ConfigureAwait(false);
        }
    }

    private void VisitDestination(object? sender, PdfPageDestination destination)
    {
        if (_pdf is not { } document || destination.PageNumber < 1 || destination.PageNumber > document.PageCount)
            return;
        _restoredView = null;
        _pendingDestination = destination;
        if (destination.PageNumber != _page + 1) _ = RenderAsync(destination.PageNumber - 1);
        else ApplyPendingDestination();
    }

    private void ApplyPendingDestination()
    {
        if (_pendingDestination is not { } target || target.PageNumber != _page + 1 ||
            _bitmap is null || _tools.Message.Length != 0 || _scroll is not { } scroll)
            return;
        _pendingDestination = null;
        if (target.Left.HasValue || target.Top.HasValue)
            scroll.UpdateLayout();
        var point = new Point((target.Left ?? 0) * _tools.PageWidth, (target.Top ?? 0) * _tools.PageHeight);
        if (_pageImage is { } image && scroll.Content is UIElement content)
            point = image.TranslatePoint(point, content);
        scroll.ScrollToHorizontalOffset(target.Left.HasValue ? point.X : 0);
        scroll.ScrollToVerticalOffset(target.Top.HasValue ? point.Y : 0);
    }
}
