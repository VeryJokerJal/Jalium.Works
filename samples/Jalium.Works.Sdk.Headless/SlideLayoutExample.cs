using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideLayoutExample
{
    internal const string Verified = "Reopened native slide guides and verified undoable snapping and equal spacing.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var a = Shape(10, 15, 20);
        var b = Shape(70, 60, 30);
        var c = Shape(160, 40, 40);
        var slide = DocumentFactory.CreateSlide() with { Objects = [a, b, c] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 360, 200));
        var guide = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 22);
        var view = new SlideViewSettings(20, 10, ShowGrid: true, ShowRulers: true) { Guides = [guide] };
        PowerPointSdk.SetViewSettings(session, view);
        PowerPointSdk.NudgeObjects(session, slide.Id, [a.Id], 1, 0);
        if (PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Bounds.X != 22 || !session.Undo() ||
            PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Bounds.X != 10)
            throw new InvalidDataException("The grid nudge did not snap to the nearby reference line and undo cleanly.");
        PowerPointSdk.ArrangeObjects(session, slide.Id, [a.Id, b.Id, c.Id], SlideArrangeKind.DistributeHorizontally);
        var arranged = PowerPointSdk.GetDocument(session).Slides[0].Objects;
        if (arranged[1].Bounds.X != 80 || arranged[0].Id != a.Id || arranged[2].Id != c.Id)
            throw new InvalidDataException("The selected objects did not retain equal edge-to-edge gaps and layer order.");
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format, cancellationToken: token);
            output.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(output,
                new WorksOpenOptions("arranged" + DocumentStore.Extension(format)), token);
            var restored = PowerPointSdk.GetViewSettings(reopened);
            if (!reopened.Compatibility.IsEmpty || restored.GridWidth != 20 || !restored.ShowRulers || !restored.Guides.SequenceEqual([guide]) ||
                !PowerPointSdk.GetDocument(reopened).Slides[0].Objects.Select(item => (item.Id, item.Bounds))
                    .SequenceEqual(arranged.Select(item => (item.Id, item.Bounds))))
                throw new InvalidDataException("The editable layout settings or arranged positions changed on reopen.");
        }
        Console.WriteLine(Verified);

        static SlideObject Shape(double x, double y, double width) => new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(x, y, width, 36));
    }
}
