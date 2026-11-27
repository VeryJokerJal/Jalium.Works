using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideRehearsalExample
{
    internal const string Verified = "Reopened a single-page rehearsal in PPTX and JWORK with original animation and other page timing.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new LogicalBounds(120, 80, 340, 140), "Quarter delivery");
        var first = DocumentFactory.CreateSlide() with
        {
            Objects = [shape],
            Transition = new SlideTransition(SlideTransitionKind.Fade, DurationMilliseconds: 450),
            Animations = [new SlideAnimation(Guid.NewGuid(), shape.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 240)]
        };
        var second = DocumentFactory.CreateSlide() with
        {
            Transition = new SlideTransition(SlideTransitionKind.Wipe, DurationMilliseconds: 350, AdvanceAfterMilliseconds: 4200)
        };
        var deck = new PresentationDocument(Guid.NewGuid(), [first, second]);
        await using var session = PowerPointSdk.FromDocument(deck);
        PowerPointSdk.SetRehearsal(session, [new(first.Id, new SlideRehearsal(1600, [540]))]);
        var rerecorded = new SlideRehearsal(1950, [730]);
        var result = PowerPointSdk.SetRehearsal(session, [new(first.Id, rerecorded)]);
        if (result.Revision != 2 || !session.Undo() || PowerPointSdk.GetRehearsal(session).Single().Take?.DurationMilliseconds != 1600 ||
            !session.Redo())
            throw new InvalidDataException("The single-slide rerecord did not restore its predecessor on undo.");

        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            await using var opened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions("rehearsal" + DocumentStore.Extension(format)), token);
            var projection = PowerPointSdk.GetDocument(opened);
            var replay = PowerPointSdk.GetRehearsal(opened).Single();
            if (replay.SlideId != first.Id || replay.Take?.DurationMilliseconds != 1950 ||
                !replay.Take.AnimationClicks.SequenceEqual([730u]) || projection.Slides[0].Transition?.AdvanceAfterMilliseconds != 980 ||
                projection.Slides[1].Transition != second.Transition || projection.Slides[1].Rehearsal is not null ||
                !PowerPointSdk.GetAnimations(opened, first.Id).SequenceEqual(first.Animations) || !opened.Compatibility.IsEmpty)
                throw new InvalidDataException("Opening the recorded talk changed its timing or neighboring slide.");
            var before = PowerPointSdk.EvaluateAnimations(opened, first.Id, 700, [.. replay.Take.AnimationClicks.Select(time => (long)time)]);
            var during = PowerPointSdk.EvaluateAnimations(opened, first.Id, 850, [.. replay.Take.AnimationClicks.Select(time => (long)time)]);
            if (before.Opacities[shape.Id] != 0 || during.Opacities[shape.Id] != .5)
                throw new InvalidDataException("The recorded click did not reproduce the authored fade.");
        }
        Console.WriteLine(Verified);
    }
}
