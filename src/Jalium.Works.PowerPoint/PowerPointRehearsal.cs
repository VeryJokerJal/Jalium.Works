using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Returns pages with a rehearsal take in the requested presentation revision.</summary>
    public static ImmutableArray<SlideRehearsalUpdate> GetRehearsal(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).Slides.Where(slide => slide.Rehearsal is not null)
            .Select(slide => new SlideRehearsalUpdate(slide.Id, slide.Rehearsal)).ToImmutableArray();

    /// <summary>Applies a set of per-slide takes as a single revision against the expected presentation.</summary>
    public static EditResult SetRehearsal(WorksSession session, ImmutableArray<SlideRehearsalUpdate> updates,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument)
            throw new ArgumentException("仅演示文稿支持排练计时。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.rehearsal",
            [new SetSlideRehearsal(updates)]));
    }
}
