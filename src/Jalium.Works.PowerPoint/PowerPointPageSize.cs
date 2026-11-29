using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Reads the common slide dimensions in points.</summary>
    public static PresentationPageSize GetPageSize(WorksSession session, long? revision = null)
    {
        var deck = GetDocument(session, revision);
        return new(deck.Width, deck.Height);
    }

    /// <summary>Resizes the presentation and its content in a single undoable revision.</summary>
    public static EditResult SetPageSize(WorksSession session, double widthPoints, double heightPoints,
        PresentationResizeMode mode = PresentationResizeMode.Fit, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.page-size",
            [new SetPresentationPageSize(widthPoints, heightPoints, mode)]));
    }
}
