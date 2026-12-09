using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideDesignLibraryExample
{
    internal const string Verified = "Verified independent slide masters, editable layouts, and atomic reassignment.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = PowerPointSdk.Create();
        var first = PowerPointSdk.AddSlideMaster(session, "Project");
        var layout = PowerPointSdk.AddSlideLayout(session, first.MasterId, "Project overview", SlideLayoutPreset.TwoContent);
        var slideId = PowerPointSdk.GetDocument(session).Slides[0].Id;
        PowerPointSdk.SetSlideLayout(session, slideId, layout.LayoutId);
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var title = slide.Objects[0];
        PowerPointSdk.MoveObjects(session, slideId, [title.Id], 12, 0, bypassSnapping: true);
        var copy = PowerPointSdk.AddSlideMaster(session, "Client", copyFrom: first.MasterId);
        var catalog = PowerPointSdk.GetDesign(session)!;
        var destination = catalog.Layouts.Single(item => item.MasterId == copy.MasterId && item.Name == "Project overview");
        PowerPointSdk.RenameSlideLayout(session, destination.Id, "Client overview");
        PowerPointSdk.RemoveSlideMaster(session, first.MasterId, destination.Id);
        if (!session.Undo() || PowerPointSdk.GetDocument(session).Slides[0].Design?.LayoutId != layout.LayoutId || !session.Redo())
            throw new InvalidDataException("Deleting a slide master must reassign its slides in one undoable revision.");

        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, DocumentFormat.Pptx, cancellationToken: token);
        output.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(output, new WorksOpenOptions("design-library.pptx"), token);
        var result = PowerPointSdk.GetDocument(reopened);
        var restoredTitle = result.Slides[0].Objects.Single(item => item.Id == title.Id);
        if (result.Design is not { Masters.Length: 1, Layouts.Length: 3, Themes.Length: 1 } design ||
            design.Masters[0].Name != "Client" || result.Slides[0].Design?.LayoutId != destination.Id ||
            design.Layouts.Single(item => item.Id == destination.Id).Name != "Client overview" ||
            Math.Abs(restoredTitle.Bounds.X - title.Bounds.X - 12) > .001 || reopened.Compatibility.Length != 0)
            throw new InvalidDataException("The slide master relationship, layout name or local position changed on reopen.");
        Console.WriteLine(Verified);
    }
}
