using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideMorphExample
{
    internal const string Verified = "Reopened native Morph and verified deterministic matched, interpolated and faded frames.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var start = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(30, 30, 75, 65), Fill: "#204060");
        var finish = new SlideObject(Guid.NewGuid(), SlideObjectKind.Ellipse, new(150, 70, 110, 90), Fill: "#6080A0");
        var leaving = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(20, 10, 180, 33), "First-scene annotation");
        var first = DocumentFactory.CreateSlide() with { Objects = [start, leaving] };
        var next = DocumentFactory.CreateSlide() with { Objects = [finish] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, next]));
        PowerPointSdk.SetMorphKey(session, first.Id, start.Id, "Milestone");
        PowerPointSdk.SetMorphKey(session, next.Id, finish.Id, "Milestone");
        var transition = new SlideTransition(SlideTransitionKind.Morph, 1600);
        PowerPointSdk.SetTransition(session, next.Id, transition);
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var file = new MemoryStream();
            await session.SaveCopyAsync(file, format, cancellationToken: token);
            file.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(file, new WorksOpenOptions("morph" + DocumentStore.Extension(format)), token);
            var plan = PowerPointSdk.CreateMorphPlan(reopened, first.Id, next.Id);
            var middle = plan.Evaluate(.5).Layers;
            var shape = middle.Single(layer => layer.Object.Id == finish.Id);
            if (!reopened.Compatibility.IsEmpty || PowerPointSdk.GetDocument(reopened).Slides[1].Transition != transition ||
                plan.Analysis.Pairs.Length != 1 || plan.Analysis.Pairs[0].Key != "Milestone" || shape.CornerFraction != .5 ||
                shape.Object.Bounds.X != 90 || shape.Object.Fill != "#406080" ||
                middle.Single(layer => layer.Object.Id == leaving.Id).Opacity != .5 || !middle.SequenceEqual(plan.Evaluate(.5).Layers))
                throw new InvalidDataException("The persisted Morph pairing or intermediate frame changed.");
        }
        Console.WriteLine(Verified);
    }
}
