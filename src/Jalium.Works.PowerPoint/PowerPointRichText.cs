using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Reads editable paragraphs and runs, including the plain text of older text boxes.</summary>
    public static SlideRichText GetRichText(WorksSession session, Guid slideId, Guid objectId, long? revision = null)
    {
        var (_, shape) = RichTextShape(GetDocument(session, revision), slideId, objectId);
        return shape.RichText ?? SlideRichText.FromPlainText(shape.Text);
    }

    /// <summary>Updates a text body and optional box layout settings in one undoable revision.</summary>
    public static EditResult SetRichText(WorksSession session, Guid slideId, Guid objectId, SlideRichText content,
        SlideTextBox? textBox = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(content);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("仅演示文稿支持幻灯片富文本。", nameof(session));
        var (slide, shape) = RichTextShape(deck, slideId, objectId);
        var changed = shape.WithRichText(content) with { TextBox = textBox ?? shape.TextBox };
        var slides = deck.Slides.Replace(slide, slide with { Objects = slide.Objects.Replace(shape, changed) });
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.rich-text", [new SetSlides(slides)]));
    }

    internal static bool CanEditRichText(SlideObject? item) => item?.Kind is SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse;

    private static (Slide Slide, SlideObject Shape) RichTextShape(PresentationDocument deck, Guid slideId, Guid objectId)
    {
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId);
        var shape = slide?.Objects.FirstOrDefault(item => item.Id == objectId);
        if (slide is null || shape is null || !CanEditRichText(shape))
            throw new ArgumentException("未找到可以设置富文本的对象。", nameof(objectId));
        return (slide, shape);
    }
}
