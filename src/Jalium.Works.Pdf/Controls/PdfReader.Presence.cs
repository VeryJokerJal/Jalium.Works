using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Pdf;

public partial class PdfReader : IWorksPresenceSurface
{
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
