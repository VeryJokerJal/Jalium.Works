using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Pdf;

public partial class PdfReader : IWorksPresenceSurface
{
    private RemoteSearchLocation? _pendingTextHit;
    private RemoteSearchNavigation? _pendingAnnotationHit;
    private bool _readOnlySearchReview;

    /// <summary>Queue resolved page text or a visible discussion while the verified PDF opens.</summary>
    public bool SelectSearchResult(RemoteSearchNavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        if (_disposed || IsPrintPreview || navigation.DocumentId == Guid.Empty || navigation.Revision < 0 ||
            _model?.Id != navigation.ModelId || navigation.ToEditorLocation() is not RemotePagePresence page ||
            _pdf is { } loaded && (page.PageNumber > loaded.PageCount ||
                _access is not { Info.IsEncrypted: false, Info.MayExtract: true })) return false;
        if (_tools.AnnotationsVisible && _annotationPane?.IsEditing == true) return false;
        DismissAnnotations();
        _search.Cancel();
        _tools.ClearSearchResults();
        _restoredView = null;
        _readOnlySearchReview = Session?.IsReadOnly == true;
        if (navigation.Location.Kind == RemoteSearchLocationKind.PdfAnnotation)
        {
            _pendingTextHit = null;
            _pendingAnnotationHit = navigation;
            if (_pdf is null) return true;
            SelectReviewPage(page.PageNumber);
            OpenPendingAnnotation();
            return true;
        }
        _pendingTextHit = navigation.Location;
        if (_pdf is null) return true;
        SelectReviewPage(page.PageNumber);
        if (_textPage is { } current && current.PageNumber == page.PageNumber) return RevealTextHit(current);
        LoadTextPage();
        return true;
    }

    private int OpeningPage(int pageCount)
    {
        if (_pendingAnnotationHit is { Location.PageNumber: int pageNumber })
        {
            if (pageNumber <= pageCount && _access is { Info.IsEncrypted: false, Info.MayExtract: true })
                return pageNumber - 1;
            CancelAnnotationHit();
        }
        if (_pendingTextHit is { PageNumber: int page } && page <= pageCount &&
            _access is { Info.IsEncrypted: false, Info.MayExtract: true }) return page - 1;
        if (_pendingTextHit is not null) CancelTextHit();
        return PageForView(pageCount);
    }

    private void OpenPendingAnnotation()
    {
        if (_pendingAnnotationHit?.Location.PageNumber != CurrentPageNumber || _annotationPane is null || _pdf is null) return;
        if (!_tools.AnnotationsVisible) ToggleAnnotations();
        else RefreshAnnotations();
    }

    private void CancelAnnotationHit()
    {
        if (_pendingAnnotationHit is null) return;
        _pendingAnnotationHit = null;
        Report?.Invoke("此页无法核对原批注，请重新搜索。");
    }

    private bool RevealTextHit(PdfTextPage page)
    {
        if (_pendingTextHit is not { } location || location.PageNumber != page.PageNumber ||
            _model?.Id != location.TargetId || page.PageNumber != CurrentPageNumber) return false;
        if (page.SelectText(location.Start, location.Length) is not { } selection)
        {
            CancelTextHit();
            return false;
        }
        _pendingTextHit = null;
        LocateFindMatch(page.PageNumber, selection.Bounds);
        return true;
    }

    private void CancelTextHit()
    {
        if (_pendingTextHit is null) return;
        _pendingTextHit = null;
        Report?.Invoke("此页无法定位原来的文字，请在 PDF 中重新查找。");
    }

    public RemotePresenceLocation? CapturePresenceLocation() =>
        _pdf is null ? null : new RemotePagePresence(CurrentPageNumber);

    public void ShowPresencePeers(IReadOnlyList<RemotePresenceParticipant> peers)
    {
        // The review panel presents PDF collaborators' page positions; there is no PDF text caret here.
    }

    public string? DescribePresenceLocation(RemotePresenceLocation location) =>
        location is RemotePagePresence page && _pdf is { } pdf && page.PageNumber <= pdf.PageCount
            ? $"第 {page.PageNumber} 页" : null;

    public bool LocatePresence(RemotePresenceLocation location)
    {
        if (location is not RemotePagePresence page || _pdf is not { } pdf ||
            page.PageNumber < 1 || page.PageNumber > pdf.PageCount) return false;
        SelectReviewPage(page.PageNumber);
        return true;
    }
}
