using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Reads the linked theme, master and layout catalog from a presentation revision.</summary>
    public static PresentationDesign? GetDesign(WorksSession session, long? revision = null)
        => GetDocument(session, revision).Design;

    /// <summary>Creates an editable theme with blank and title-and-content layouts sized for this presentation.</summary>
    public static PresentationDesign CreateDesign(WorksSession session)
        => CreateDesign(GetDocument(session));

    /// <summary>Applies a design catalog atomically, optionally assigning a layout to previously unassigned slides.</summary>
    public static EditResult SetDesign(WorksSession session, PresentationDesign design, Guid? initialLayoutId = null, long? expectedRevision = null)
        => ApplyDesignEdit(session, new SetPresentationDesign(design, initialLayoutId), expectedRevision);

    /// <summary>Applies a design catalog and the embedded pictures used by its paragraph styles.</summary>
    public static EditResult SetDesignWithPictures(WorksSession session, PresentationDesign design, ImmutableArray<RasterAsset> pictures,
        Guid? initialLayoutId = null, long? expectedRevision = null)
        => ApplyDesignEdit(session, new SetPresentationDesign(design, initialLayoutId) { AddAssets = pictures }, expectedRevision);

    /// <summary>Changes a slide's native layout, preserving local formatting on matching placeholders.</summary>
    public static EditResult SetSlideLayout(WorksSession session, Guid slideId, Guid layoutId, long? expectedRevision = null)
        => ApplyDesignEdit(session, new SetPresentationSlideLayout(slideId, layoutId), expectedRevision);

    /// <summary>Replaces master artwork and applies the result to associated layouts and slides.</summary>
    public static EditResult SetMasterArtwork(WorksSession session, Guid masterId, ImmutableArray<SlideObject> artwork,
        ImmutableArray<RasterAsset> addAssets = default, ImmutableArray<SlideVisualAsset> addVisualAssets = default, long? expectedRevision = null)
        => ApplyDesignEdit(session, new SetPresentationArtwork(masterId, SlideArtworkLayer.Master, artwork, addAssets, addVisualAssets), expectedRevision);

    /// <summary>Replaces artwork shared by all slides using the named layout.</summary>
    public static EditResult SetLayoutArtwork(WorksSession session, Guid layoutId, ImmutableArray<SlideObject> artwork,
        ImmutableArray<RasterAsset> addAssets = default, ImmutableArray<SlideVisualAsset> addVisualAssets = default, long? expectedRevision = null)
        => ApplyDesignEdit(session, new SetPresentationArtwork(layoutId, SlideArtworkLayer.Layout, artwork, addAssets, addVisualAssets), expectedRevision);

    private static EditResult ApplyDesignEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.design", [edit]));
    }

    internal static PresentationDesign CreateDesign(PresentationDocument document)
    {
        var theme = new SlideThemeDesign(Guid.NewGuid(), "Jalium Works", SlideDesignProjection.DefaultColors,
            SlideTextBox.DefaultLatinFont, SlideTextBox.DefaultLatinFont, SlideTextBox.DefaultEastAsianFont, SlideTextBox.DefaultEastAsianFont);
        double margin = document.Width * .08, width = Math.Max(1, document.Width - 2 * margin);
        var text = new SlidePaint("tx1", FromTheme: true);
        var title = new SlidePlaceholderDefinition(0, "title", new(
            new(margin, document.Height * .10, width, Math.Max(1, document.Height * .16)), PointSize: 36, Bold: true, TextColor: text,
            LatinFont: "+mj-lt", EastAsianFont: "+mj-ea"));
        var body = new SlidePlaceholderDefinition(1, "body", new(
            new(margin, document.Height * .31, width, Math.Max(1, document.Height * .59)), PointSize: 22, TextColor: text,
            LatinFont: "+mn-lt", EastAsianFont: "+mn-ea"));
        var master = new SlideMasterDesign(Guid.NewGuid(), "默认母版", theme.Id, [title, body], new("bg1", FromTheme: true));
        return new([theme], [master],
        [
            new(Guid.NewGuid(), "空白", master.Id, []),
            new(Guid.NewGuid(), "标题和内容", master.Id, [new(0, "title", new()), new(1, "obj", new())], Type: "obj")
        ]);
    }

    /// <summary>Creates a slide with the layout's editable placeholders and a new identity.</summary>
    public static Slide CreateFromLayout(SlideLayoutDesign layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var id = Guid.NewGuid();
        return new(id, null, SlideDesignProjection.CreatePlaceholders(id, layout).ToImmutableArray()) { Design = new(layout.Id) };
    }
}
