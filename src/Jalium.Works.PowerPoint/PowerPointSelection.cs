using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>The name, stacking position and visibility of a slide object in its group hierarchy.</summary>
public sealed record SlideSelectionObject(Guid Id, Guid? ParentId, string Name, SlideObjectKind Kind, int Depth,
    int LayerIndex, bool Hidden, bool HiddenByAncestor);

public static partial class PowerPointSdk
{
    /// <summary>Gets the objects from front to back, with group members following their parent.</summary>
    public static ImmutableArray<SlideSelectionObject> GetSelectionObjects(WorksSession session, Guid slideId, long? revision = null)
    {
        var (_, slide) = SlideObjectTree.RequireSlide(GetDocument(session, revision), slideId);
        return [.. SlideObjectSelection.Layers(slide.Objects).Select(entry => new SlideSelectionObject(entry.Object.Id,
            entry.ParentId, SlideObjectSelection.Label(entry.Object), entry.Object.Kind, entry.Depth, entry.Index,
            entry.Object.Hidden, entry.HiddenByAncestor))];
    }

    /// <summary>Edits an object's name, visibility or zero-based layer position in one undoable operation.</summary>
    public static EditResult SetObjectProperties(WorksSession session, Guid slideId, Guid objectId, string? name = null,
        bool? hidden = null, int? layerIndex = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument) throw new ArgumentException("仅演示文稿支持对象层级。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.object.properties",
            [new SetSlideObjectProperties(slideId, objectId, name, hidden, layerIndex)]));
    }
}
