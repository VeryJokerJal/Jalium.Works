using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.Pdf;

[TemplatePart(Name = "PART_PdfPageLinks", Type = typeof(PdfPageLinksPanel))]
public partial class PdfReader
{
    private readonly LatestUiRequest _pageLinkWork = new();
    private PdfPageLinksPanel? _pageLinksPanel;
    private ImmutableArray<PdfPageLink> _pageLinks = [];
    private int _linksPage;

    /// <summary>Raised after a user activates a web or mail link. The host decides how to open it.</summary>
    public event EventHandler<Uri>? ExternalLinkRequested;

    private bool PageLinksActive => !_pageLinks.IsEmpty && _bitmap is not null && !_tools.AnnotationsVisible && !_tools.RedactionVisible;

    private void AttachPageLinks()
    {
        _pageLinksPanel = GetTemplateChild("PART_PdfPageLinks") as PdfPageLinksPanel;
        ShowPageLinks();
        LoadPageLinks();
    }

    private void DetachPageLinks()
    {
        _pageLinksPanel?.SetLinks([], ActivatePageLink);
        _pageLinksPanel = null;
    }

    private void ResetPageLinks()
    {
        _pageLinkWork.Cancel();
        _linksPage = 0;
        _pageLinks = [];
        ShowPageLinks();
    }

    private void ShowPageLinks()
    {
        _pageLinksPanel?.SetLinks(_pageLinks, ActivatePageLink);
        _tools.PageLinksChanged();
    }

    private void LoadPageLinks()
    {
        if (_pageLinksPanel is null || _bitmap is null || _access is not { } access || _linksPage == _page + 1) return;
        _linksPage = _page + 1;
        _ = ReadLinksAsync(access, _linksPage);
    }

    private async Task ReadLinksAsync(PdfReadAccess access, int page)
    {
        using var request = _pageLinkWork.Begin();
        if (request is null) return;
        try
        {
            var links = await access.ReadPageLinksAsync(page, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!ReferenceEquals(_access, access) || _page + 1 != page) return;
                _pageLinks = links;
                ShowPageLinks();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The page remains readable if the annotation graph is unsupported.
        }
    }

    private void ActivatePageLink(object sender, RoutedEventArgs e)
    {
        if (!PageLinksActive || sender is not PdfPageLinkButton { Link: { } link } button ||
            link.Annotation.PageNumber != _page + 1) return;
        e.Handled = true;
        if (link.Destination is { } destination)
        {
            if (destination.PageNumber != _page + 1 && button.IsKeyboardFocused) _pageBox?.Focus();
            VisitDestination(this, destination);
        }
        else if (link.ExternalUri is { } address)
            ExternalLinkRequested?.Invoke(this, address);
    }

    private sealed partial class ReaderTools
    {
        public Visibility PageLinksVisibility => UiState.Visible(_owner.PageLinksActive);

        internal void PageLinksChanged() => Notify(nameof(PageLinksVisibility));
    }
}
