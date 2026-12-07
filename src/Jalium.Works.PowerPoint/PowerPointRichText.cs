using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>The frame and font scale in slide points and as a ratio of the requested font, respectively.</summary>
public sealed record SlideTextFitPreview(LogicalBounds Bounds, double FontScale, bool HasOverflow);

public static partial class PowerPointSdk
{
    /// <summary>Reads editable paragraphs and runs, including the plain text of older text boxes.</summary>
    public static SlideRichText GetRichText(WorksSession session, Guid slideId, Guid objectId, long? revision = null)
    {
        var (_, shape) = RichTextShape(GetDocument(session, revision), slideId, objectId);
        return shape.RichText ?? SlideRichText.FromPlainText(shape.Text);
    }

    /// <summary>Measures a text frame in the current font environment without changing the presentation.</summary>
    public static SlideTextFitPreview PreviewTextFit(WorksSession session, Guid slideId, Guid objectId,
        SlideRichText? proposedContent = null, SlideTextBox? proposedTextBox = null, long? revision = null)
    {
        var (_, shape) = RichTextShape(GetDocument(session, revision), slideId, objectId);
        var candidate = proposedContent is null ? shape : shape.WithRichText(proposedContent);
        proposedTextBox?.Validate();
        return InspectTextFit(candidate with { TextBox = proposedTextBox ?? candidate.TextBox });
    }

    /// <summary>Updates a text body, its box layout and any automatic frame expansion in one undoable revision.</summary>
    public static EditResult SetRichText(WorksSession session, Guid slideId, Guid objectId, SlideRichText content,
        SlideTextBox? textBox = null, long? expectedRevision = null) =>
        SetRichTextWithPictures(session, slideId, objectId, content, default, textBox, expectedRevision);

    /// <summary>Applies rich text and any new embedded picture markers in one undoable revision.</summary>
    public static EditResult SetRichTextWithPictures(WorksSession session, Guid slideId, Guid objectId, SlideRichText content,
        ImmutableArray<RasterAsset> pictures, SlideTextBox? textBox = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(content);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("仅演示文稿支持幻灯片富文本。", nameof(session));
        var (slide, shape) = RichTextShape(deck, slideId, objectId);
        textBox?.Validate();
        var changed = DocumentOutput.FitSlideTextFrame(shape.WithRichText(content) with { TextBox = textBox ?? shape.TextBox });
        var slides = deck.Slides.Replace(slide, slide with { Objects = slide.Objects.Replace(shape, changed) });
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.rich-text",
            [new SetSlides(slides, pictures)]));
    }

    internal static SlideTextFitPreview InspectTextFit(SlideObject shape)
    {
        var (bounds, scale, overflow) = DocumentOutput.InspectSlideTextFit(shape);
        return new(bounds, scale, overflow);
    }

    internal static Slide FitTextFrames(Slide slide, IReadOnlySet<Guid>? selection = null)
    {
        var frames = slide.Objects;
        ImmutableArray<SlideObject>.Builder? fitted = null;
        for (int index = 0; index < frames.Length; index++)
        {
            var shape = frames[index];
            if (selection is not null && !selection.Contains(shape.Id)) continue;
            var expanded = DocumentOutput.FitSlideTextFrame(shape);
            if (ReferenceEquals(shape, expanded)) continue;
            fitted ??= frames.ToBuilder();
            fitted[index] = expanded;
        }
        return fitted is null ? slide : slide with { Objects = fitted.MoveToImmutable() };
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
