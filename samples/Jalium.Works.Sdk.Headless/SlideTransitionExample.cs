using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideTransitionExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = PowerPointSdk.Create();
        var original = PowerPointSdk.GetDocument(session).Slides[0];
        var settings = new SlideTransition(SlideTransitionKind.Wipe, 1234, SlideTransitionDirection.Up,
            AdvanceOnClick: false, AdvanceAfterMilliseconds: 2500);
        var edited = original with { Transition = settings };
        var change = session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(),
            "sdk-sample", [new SetSlides([edited])]));
        if (!change.Changed || PowerPointSdk.GetDocument(session, change.Revision).Slides[0].Transition != settings ||
            !session.Undo() || PowerPointSdk.GetDocument(session).Slides[0].Transition is not null ||
            !session.Redo() || PowerPointSdk.GetDocument(session).Slides[0].Transition != settings)
            throw new InvalidDataException("The SDK did not commit, undo and redo the typed slide transition.");

        foreach (var (format, fileName) in new[] { (DocumentFormat.Pptx, "transition.pptx"), (DocumentFormat.Works, "transition.jwork") })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            if (format == DocumentFormat.Pptx)
            {
                VerifyPptxMarkup(copy);
                copy.Position = 0;
            }
            await using var opened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions(fileName), token);
            if (PowerPointSdk.GetDocument(opened).Slides.Single().Transition != settings)
                throw new InvalidDataException($"The transition effect, duration or advance settings changed in {fileName}.");
        }
        Console.WriteLine("Edited and reopened a slide transition in PPTX and JWORK with exact duration and advance timing.");
    }

    private static void VerifyPptxMarkup(Stream copy)
    {
        XNamespace presentation = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace office2010 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
        XNamespace compatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";
        using var package = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true);
        using var part = package.GetEntry("ppt/slides/slide1.xml")!.Open();
        var alternatives = XElement.Load(part).Element(compatibility + "AlternateContent");
        var transition = alternatives?.Element(compatibility + "Choice")?.Element(presentation + "transition");
        var fallback = alternatives?.Element(compatibility + "Fallback")?.Element(presentation + "transition");
        if ((string?)transition?.Attribute(office2010 + "dur") != "1234" ||
            (string?)transition?.Attribute("advClick") != "0" || (string?)transition?.Attribute("advTm") != "2500" ||
            (string?)transition?.Element(presentation + "wipe")?.Attribute("dir") != "u" ||
            (string?)fallback?.Attribute("advTm") != "2500")
            throw new InvalidDataException("The PPTX package lacks native transition duration, direction or advance settings.");
    }
}
