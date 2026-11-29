using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Inserts ordered inline pictures at a UTF-16 paragraph position in one undoable change.</summary>
    public static EditResult PasteImages(WorksSession session, TextRangePoint destination,
        ImmutableArray<WorksClipboardImage> images, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not TextDocument text) throw new ArgumentException("粘贴目标需要是正文。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.images",
            [ImagePasteEdit(text, destination, images)]));
    }

    internal static EditBatch ImagePasteEdit(TextDocument text, TextRangePoint destination, ImmutableArray<WorksClipboardImage> images)
    {
        ArgumentNullException.ThrowIfNull(destination);
        WorksClipboard.ValidateImages(images);
        var paragraph = text.Paragraphs.FirstOrDefault(item => item.Id == destination.ParagraphId)
            ?? throw new ArgumentException("找不到要粘贴图片的正文段落。", nameof(destination));
        if (destination.Offset < 0 || destination.Offset > paragraph.Text.Length ||
            !TextNavigation.Boundary(paragraph.Text, destination.Offset))
            throw new ArgumentOutOfRangeException(nameof(destination), "图片位置超出正文范围。");
        var page = text.GetFirstPageGeometry();
        double width = Math.Min(360, page.Width - page.Left - page.Right);
        double height = Math.Min(360, page.Height - page.Top - page.Bottom);
        var edits = images.Select(source =>
        {
            var size = WorksClipboard.FitImage(source, .75, width, height);
            var picture = new TextPicture(Guid.NewGuid(), source.Asset.Id, size.Width, size.Height,
                source.Crop, source.Rotation, source.AlternateText);
            return (DocumentEdit)new SetParagraphPicture(paragraph.Id, picture, destination.Offset, source.Asset);
        }).ToImmutableArray();
        return new(edits);
    }
}
