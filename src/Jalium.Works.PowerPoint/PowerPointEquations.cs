using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public sealed record SlideEquationLocation(int Paragraph, int Offset, MathExpression Expression, bool Display);

public static partial class PowerPointSdk
{
    /// <summary>Lists structured equations using zero-based paragraphs and UTF-16 offsets within each paragraph.</summary>
    public static ImmutableArray<SlideEquationLocation> GetEquations(WorksSession session, Guid slideId, Guid objectId, long? revision = null) =>
        FindEquations(GetRichText(session, slideId, objectId, revision));

    /// <summary>Inserts an editable equation at the center of a slide, optionally using the supplied bounds in points.</summary>
    public static EditResult InsertEquation(WorksSession session, Guid slideId, MathExpression expression, LogicalBounds? bounds = null,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var deck = GetDocument(session, snapshot.Revision);
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId) ?? throw new ArgumentException("未找到幻灯片。", nameof(slideId));
        var shape = CreateEquationShape(deck, expression, bounds);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.equation.insert",
            [new SetSlides(deck.Slides.Replace(slide, slide with { Objects = slide.Objects.Add(shape) }))]));
    }

    /// <summary>Inserts an inline equation or replaces a range in one editable paragraph.</summary>
    public static EditResult SetInlineEquation(WorksSession session, Guid slideId, Guid objectId, int paragraph, int offset, int length,
        MathExpression expression, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var rich = GetRichText(session, slideId, objectId, snapshot.Revision);
        if ((uint)paragraph >= (uint)rich.Paragraphs.Length) throw new ArgumentOutOfRangeException(nameof(paragraph));
        var edited = rich.Paragraphs[paragraph].WithEquation(offset, length, expression);
        return SetRichText(session, slideId, objectId, new(rich.Paragraphs.SetItem(paragraph, edited)), expectedRevision: snapshot.Revision);
    }

    internal static SlideObject CreateEquationShape(PresentationDocument deck, MathExpression expression, LogicalBounds? bounds = null)
    {
        double width = deck.Width * .55, height = deck.Height * .24;
        var frame = bounds ?? new LogicalBounds((deck.Width - width) / 2, (deck.Height - height) / 2, width, height);
        return new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, frame, PointSize: Math.Clamp(deck.Height / 14, 12, 56),
            Alignment: ParagraphAlignment.Center)
        {
            TextBox = SlideTextBox.DefaultFor(SlideObjectKind.Text) with { Fit = SlideTextFit.ShrinkText, Anchor = SlideTextAnchor.Center }
        }.WithRichText(new([new SlideRichParagraph([SlideTextRun.FromEquation(expression, display: true)])]));
    }

    internal static ImmutableArray<SlideEquationLocation> FindEquations(SlideRichText? rich)
    {
        if (rich is null) return [];
        var locations = ImmutableArray.CreateBuilder<SlideEquationLocation>();
        for (int paragraph = 0; paragraph < rich.Paragraphs.Length; paragraph++)
        {
            int offset = 0;
            foreach (var run in rich.Paragraphs[paragraph].Runs)
            {
                if (run.Equation is { } expression) locations.Add(new(paragraph, offset, expression, run.DisplayEquation));
                offset += run.Text.Length;
            }
        }
        return locations.ToImmutable();
    }
}
