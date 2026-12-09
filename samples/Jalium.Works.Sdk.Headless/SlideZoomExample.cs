using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideZoomExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        Slide overview = new(Guid.NewGuid(), "#FFFFFF", []);
        Slide hidden = new(Guid.NewGuid(), "#34345C", [], Hidden: true);
        Slide results = new(Guid.NewGuid(), "#316981", []);
        var chapter = new PresentationSection(Guid.NewGuid(), "Results", [hidden.Id, results.Id]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [overview, hidden, results])
        {
            Sections = [new(Guid.NewGuid(), "Overview", [overview.Id]), chapter]
        });
        SlideZoom page = new(SlideZoomTargetKind.Slide, hidden.Id, true, 420, false);
        await PowerPointSdk.InsertZoomAsync(session, overview.Id, page, cancellationToken: token);
        await PowerPointSdk.InsertSummaryZoomAsync(session, overview.Id, [chapter.Id], cancellationToken: token);
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format, cancellationToken: token);
            data.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("zoom" + DocumentStore.Extension(format)), token);
            var deck = PowerPointSdk.GetDocument(reopened);
            var cards = deck.Slides[0].Objects;
            if (cards[0].ClickAction?.Zoom != page || deck.Assets[cards[0].AssetId!.Value].Format != RasterFormat.Png ||
                !cards[1].IsZoomSummary || cards[1].Group?.Children.Single().ClickAction?.Zoom?.TargetId != chapter.Id)
                throw new InvalidDataException("The PowerPoint slide zoom or section summary did not round-trip.");
        }
        Console.WriteLine("Verified native PPTX and JWORK slide zoom and section summary.");
    }
}
