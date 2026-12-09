using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideMotionAnimationExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var target = new SlideObject(Guid.NewGuid(), SlideObjectKind.Ellipse, new(110, 90, 80, 80), Fill: "#4667A2");
        var path = new SlideMotionPath(default, [new(new(.25, 0), new(.06, -.13), new(.19, -.13))]);
        var flight = new SlideAnimation(Guid.NewGuid(), target.Id, SlideAnimationKind.MotionPath, SlideAnimationTrigger.WithPrevious, 900)
            { Path = path, Easing = new(.2, .2) };
        var spin = new SlideAnimation(Guid.NewGuid(), target.Id, SlideAnimationKind.Spin, SlideAnimationTrigger.WithPrevious, 900)
            { RotationDegrees = 90 };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [target]) { Animations = [flight, spin] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 800, 450));
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format, cancellationToken: token);
            data.Position = 0;
            await using var restored = await PowerPointSdk.OpenAsync(data, new("motion" + DocumentStore.Extension(format)), token);
            var frame = PowerPointSdk.EvaluateAnimations(restored, slide.Id, 900);
            if (frame.Transforms[target.Id] != new SlideAnimationTransform(200, 0, 1, 1, 90) ||
                PowerPointSdk.GetAnimations(restored, slide.Id)[0].Path?.Segments[0] != path.Segments[0])
                throw new InvalidDataException("The editable animation path or emphasis was changed during round-trip.");
        }
        Console.WriteLine("Verified native PPTX and JWORK editable motion paths and emphasis animations.");
    }
}
