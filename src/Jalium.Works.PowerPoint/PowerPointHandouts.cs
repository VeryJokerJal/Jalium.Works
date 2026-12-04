using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Reads the handout design attached to the selected presentation revision.</summary>
    public static PresentationPrintMaster? GetHandoutMaster(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).HandoutMaster;

    /// <summary>Changes the reusable handout design in one undoable revision.</summary>
    public static EditResult SetHandoutMaster(WorksSession session, PresentationPrintMaster? master, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.handout-master",
            [new SetPresentationHandoutMaster(master)]));
    }
}
