using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    public static EditResult SetEquation(WorksSession session, Guid paragraphId, TextEquation equation, int? offset = null,
        long? expectedRevision = null) => ApplyEquation(session, new SetParagraphEquation(paragraphId, equation, offset), expectedRevision);

    public static EditResult InsertDisplayEquation(WorksSession session, Guid afterParagraphId, Guid paragraphId,
        TextEquation equation, long? expectedRevision = null) =>
        ApplyEquation(session, new Jalium.Works.Engine.InsertDisplayEquation(afterParagraphId, paragraphId, equation), expectedRevision);

    public static EditResult RemoveEquation(WorksSession session, Guid paragraphId, Guid equationId, long? expectedRevision = null) =>
        ApplyEquation(session, new DeleteParagraphEquation(paragraphId, equationId), expectedRevision);

    private static EditResult ApplyEquation(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.equations", [edit]));
    }
}
