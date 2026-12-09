using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideCustomShowsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        var last = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        var show = new PresentationCustomShow(Guid.NewGuid(), "Project briefing", [last.Id, first.Id, last.Id]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, last]));
        PowerPointSdk.SetCustomShows(session, [show], show.Id);
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Odp, DocumentFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format, cancellationToken: token);
            data.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("show" + DocumentStore.Extension(format)), token);
            var deck = PowerPointSdk.GetDocument(reopened);
            if (deck.CustomShows.Single() is not { } actual || actual.Name != show.Name || deck.DefaultCustomShowId != actual.Id ||
                !PowerPointSdk.GetSlideShowOrder(reopened).SequenceEqual(show.SlideIds))
                throw new InvalidDataException("The named PowerPoint show lost its order or default selection.");
        }
        Console.WriteLine("Verified native PPTX, ODP and JWORK custom shows with repeated slides.");
    }
}
