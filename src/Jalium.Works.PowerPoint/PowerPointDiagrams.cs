using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Inserts an editable diagram and returns the group id. Bounds are in slide points.</summary>
    public static Guid CreateDiagram(WorksSession session, Guid slideId, LogicalBounds bounds, SlideDiagram diagram,
        string name = "图示", long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(diagram);
        var snapshot = session.GetSnapshot(expectedRevision);
        var (deck, slide) = SlideObjectTree.RequireSlide(snapshot.Document, slideId);
        var shape = diagram.ToShape(Guid.NewGuid(), bounds, name);
        var updated = slide with { Objects = slide.Objects.Add(shape) };
        session.ApplyCommands(new(deck.Id, snapshot.Revision, Guid.NewGuid(), "powerpoint.diagrams",
            [new SetSlides(deck.Slides.Replace(slide, updated))]));
        return shape.Id;
    }

    /// <summary>Returns a detached, immutable outline whose text is read from the current drawing.</summary>
    public static SlideDiagram GetDiagram(WorksSession session, Guid slideId, Guid objectId, long? revision = null)
    {
        var (_, slide) = SlideObjectTree.RequireSlide(GetDocument(session, revision), slideId);
        return SlideObjectTree.Find(slide.Objects, objectId) is { } found
            ? SlideDiagram.FromShape(found.Source) : throw new ArgumentException("找不到指定的图示。", nameof(objectId));
    }

    /// <summary>Commits label and outline changes as one undoable revision. Layout uses the existing group frame.</summary>
    public static EditResult SetDiagram(WorksSession session, Guid slideId, Guid objectId, SlideDiagram diagram,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(diagram);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "powerpoint.diagrams",
            [new SetSlideDiagram(slideId, objectId, diagram)]));
    }
}
