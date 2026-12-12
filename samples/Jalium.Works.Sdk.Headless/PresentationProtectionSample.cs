using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class PresentationProtectionSample
{
    internal static async Task<int> VerifyAsync(CancellationToken token)
    {
        await using var author = PowerPointSdk.Create();
        var snapshot = author.GetSnapshot();
        var deck = PowerPointSdk.GetDocument(author);
        var request = new ApplyRequest(author.DocumentId, snapshot.Revision, Guid.NewGuid(), "speaker",
            [new SetSlides(deck.Slides.SetItem(0, deck.Slides[0] with { Notes = "仅供演讲者查看" }))]);
        using var stream = new MemoryStream();
        var preview = PowerPointSdk.PreviewFinalCopy(author, snapshot.Revision);
        if (preview.RequiresConfirmation) throw new InvalidDataException("Unexpected loss in the empty presentation.");
        var receipt = await PowerPointSdk.SaveFinalCopyAsync(author, stream, snapshot.Revision, cancellationToken: token);
        if (receipt.SourceCommitted || !author.ApplyCommands(request).Changed)
            throw new InvalidDataException("The final copy changed the original.");
        stream.Position = 0;
        await using var published = await PowerPointSdk.OpenAsync(stream, new("show.bin"), token);
        if (PowerPointSdk.GetProtection(published) is not { IsReadOnly: true, IsMarkedAsFinal: true, IsSlideShowFile: true } ||
            PowerPointSdk.GetDocument(published).Slides[0].Notes == "仅供演讲者查看")
            throw new InvalidDataException("The final slideshow was not independent.");
        try
        {
            published.ApplyCommands(request with { DocumentId = published.DocumentId, BaseRevision = published.GetSnapshot().Revision });
            throw new InvalidDataException("A read-only slide edit was accepted.");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "PERMISSION_DENIED") { }
        using var original = new MemoryStream();
        await author.SaveCopyAsync(original, DocumentFormat.Pptx, cancellationToken: token);
        original.Position = 0;
        await using var show = await PowerPointSdk.OpenForShowAsync(original, new("draft.pptx"), cancellationToken: token);
        if (PowerPointSdk.GetProtection(show) is not { IsReadOnly: true, IsMarkedAsFinal: false } ||
            PowerPointSdk.GetDocument(show).Slides[0].Notes != "仅供演讲者查看")
            throw new InvalidDataException("The presenter session lost the authoring notes.");
        Console.WriteLine("WORKS_PRESENTATION_PROTECTION_OK");
        return 0;
    }
}
