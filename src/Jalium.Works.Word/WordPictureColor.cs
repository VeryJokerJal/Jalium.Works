using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Applies editable color adjustments to a body picture. Default values restore its original colors.</summary>
    public static EditResult SetPictureColor(WorksSession session, Guid paragraphId, Guid pictureId,
        PictureColorAdjustments adjustments, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!adjustments.IsValid) throw new ArgumentOutOfRangeException(nameof(adjustments));
        var snapshot = session.GetSnapshot(revision);
        var picture = BodyPicture(snapshot, paragraphId, pictureId)
            ?? throw new ArgumentException("找不到指定的正文图片。", nameof(pictureId));
        var next = picture with { ColorAdjustments = adjustments.IsIdentity ? null : adjustments };
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.picture-color",
            [new SetParagraphPicture(paragraphId, next)]));
    }
}
