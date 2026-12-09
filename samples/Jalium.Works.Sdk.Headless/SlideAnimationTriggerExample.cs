using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideAnimationTriggerExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var button = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(42, 42, 158, 42), "Toggle details", Fill: "#DEF0EA");
        var detail = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(242, 44, 303, 130), "18 projects are on track.");
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [button, detail])
        {
            Animations = [
                new(Guid.NewGuid(), detail.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 600) { TriggerObjectId = button.Id },
                new(Guid.NewGuid(), detail.Id, SlideAnimationKind.FadeOut, SlideAnimationTrigger.OnClick, 400) { TriggerObjectId = button.Id }
            ]
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var take = new SlideRehearsal(3000, []) { ObjectClicks = [new(button.Id, 700), new(button.Id, 2000)] };
        PowerPointSdk.SetRehearsal(session, [new(slide.Id, take)]);

        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format, cancellationToken: token);
            data.Position = 0;
            await using var restored = await PowerPointSdk.OpenAsync(data, new("project-status" + DocumentStore.Extension(format)), token);
            var recorded = PowerPointSdk.GetRehearsal(restored).Single().Take!;
            var opening = PowerPointSdk.EvaluateAnimationsWithTriggers(restored, slide.Id, 1000, recorded.ObjectClicks);
            var closing = PowerPointSdk.EvaluateAnimationsWithTriggers(restored, slide.Id, 2200, recorded.ObjectClicks);
            var finished = PowerPointSdk.EvaluateAnimationsWithTriggers(restored, slide.Id, 3000, recorded.ObjectClicks);
            if (!recorded.ObjectClicks.SequenceEqual(take.ObjectClicks) || opening.Opacities[detail.Id] != .5 ||
                closing.Opacities[detail.Id] != .5 || finished.Opacities[detail.Id] != 0 || finished.CompletionTime != 2400)
                throw new InvalidDataException("The object animation sequence or timing changed during round-trip.");
        }
        Console.WriteLine("Verified editable PPTX and JWORK object animation triggers and recorded clicks.");
    }
}
