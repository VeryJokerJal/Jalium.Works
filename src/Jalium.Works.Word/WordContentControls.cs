using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    public static EditResult SetContentControl(WorksSession session, Guid paragraphId, TextContentControl control, int? offset = null,
        RasterAsset? asset = null, long? expectedRevision = null) =>
        ApplyContentControlEdit(session, new SetParagraphContentControl(paragraphId, control, offset, asset), expectedRevision);

    public static EditResult RemoveContentControl(WorksSession session, Guid paragraphId, Guid controlId, long? expectedRevision = null) =>
        ApplyContentControlEdit(session, new DeleteParagraphContentControl(paragraphId, controlId), expectedRevision);

    public static EditResult SetCustomXmlItem(WorksSession session, TextCustomXmlItem item, long? expectedRevision = null) =>
        ApplyContentControlEdit(session, new SetTextCustomXmlItem(item), expectedRevision);

    public static ImmutableArray<TextContentControl> GetUnfilledRequiredControls(WorksSession session, long? revision = null)
    {
        var document = GetDocument(session, revision);
        return TextContentControls.Controls(document.Paragraphs, document.Tables).Where(control => control.Required && !control.HasValue).ToImmutableArray();
    }

    private static EditResult ApplyContentControlEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.content-controls", [edit]));
    }
}
