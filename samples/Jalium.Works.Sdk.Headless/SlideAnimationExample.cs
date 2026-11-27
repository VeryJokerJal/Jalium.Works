using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideAnimationExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(70, 90, 250, 100), "Review the quarterly totals",
            Fill: "#D8E8DB");
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [item]);
        var fade = new SlideAnimation(Guid.NewGuid(), item.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick,
            DurationMilliseconds: 800, DelayMilliseconds: 100, RepeatCount: 2, AutoReverse: true);
        var exit = new SlideAnimation(Guid.NewGuid(), item.Id, SlideAnimationKind.Disappear, SlideAnimationTrigger.AfterPrevious,
            DurationMilliseconds: 1, DelayMilliseconds: 25);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var result = PowerPointSdk.SetAnimations(session, slide.Id, [fade, exit]);
        if (!result.Changed || !session.Undo() || !PowerPointSdk.GetAnimations(session, slide.Id).IsEmpty || !session.Redo())
            throw new InvalidDataException("The typed animation edit did not have a single undo point.");

        foreach (var (format, name) in new[] { (DocumentFormat.Pptx, "timing.pptx"), (DocumentFormat.Works, "timing.jwork") })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            if (format == DocumentFormat.Pptx)
            {
                CheckTimingPart(copy);
                copy.Position = 0;
            }
            await using var reopened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions(name), token);
            if (!PowerPointSdk.GetAnimations(reopened, slide.Id).SequenceEqual([fade, exit]))
                throw new InvalidDataException($"Animation targets or timing changed in {name}.");
            var initial = PowerPointSdk.EvaluateAnimations(reopened, slide.Id, 100);
            var middle = PowerPointSdk.EvaluateAnimations(reopened, slide.Id, 700, [200]);
            var finished = PowerPointSdk.EvaluateAnimations(reopened, slide.Id, 3600, [200]);
            var seeked = PowerPointSdk.EvaluateAnimations(reopened, slide.Id, 700, [200]);
            if (initial.Opacities[item.Id] != 0 || middle.Opacities[item.Id] != .5 ||
                finished.Opacities[item.Id] != 0 || seeked.Opacities[item.Id] != .5 ||
                PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0] is not { } shape ||
                shape.Id != item.Id || shape.Bounds != item.Bounds || shape.Fill != item.Fill)
                throw new InvalidDataException($"Absolute-time playback changed its result or the source shape in {name}.");
        }
        Console.WriteLine("Reopened native PPTX and JWORK object animations and evaluated replay without changing the source shape.");
    }

    private static void CheckTimingPart(Stream copy)
    {
        using var package = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true);
        using var payload = package.GetEntry("ppt/slides/slide1.xml")!.Open();
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        var timing = XElement.Load(payload).Element(p + "timing")!;
        var fade = timing.Descendants(p + "animEffect").Single();
        var node = fade.Descendants(p + "cTn").Single();
        if ((string?)fade.Attribute("filter") != "fade" || (string?)node.Attribute("dur") != "800" ||
            (string?)node.Attribute("repeatCount") != "2000" || (string?)node.Attribute("autoRev") != "1" ||
            !timing.Descendants(p + "cTn").Any(item => (string?)item.Attribute("nodeType") == "afterEffect") ||
            !timing.Descendants(p + "strVal").Any(item => (string?)item.Attribute("val") == "hidden"))
            throw new InvalidDataException("The PPTX package lacks the native effect, active timing or exit behavior.");
    }
}
