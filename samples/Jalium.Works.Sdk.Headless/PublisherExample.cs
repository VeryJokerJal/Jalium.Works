using Jalium.Works.Publisher;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

internal static class PublisherExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var draft = PublicationDraft.Create(PublicationKind.Label) with
        {
            Mode = PublicationDataMode.CommaSeparated, CropMarks = true,
            List = "批次,茶名,净含量,产地\n00051,春茶,120 g,杭州\n00052,秋茶,80 g,武夷山"
        };
        var input = PublisherSdk.ReadDraft(PublisherSdk.SerializeDraft(draft));
        var proof = input.Compose(token);
        if (!proof.CanExport || proof.Pages.Length != 2 || proof.Pages[1].RecordNumber != 2 ||
            !proof.Document.Slides[1].Objects.Any(item => item.Text.Contains("00052", StringComparison.Ordinal)))
            throw new InvalidDataException("The second label is missing its lot number.");
        var pdf = await proof.RenderPressPdfAsync(token: token);
        if (pdf.Report.Pages.Length != 2 || Math.Abs(pdf.Report.Pages[0].TrimWidth * 25.4 / 72 - 76) > .01)
            throw new InvalidDataException("Wrong trim geometry.");
        using var bytes = new MemoryStream();
        await using var copy = proof.CreateEditableCopy();
        await copy.SaveCopyAsync(bytes, Jalium.Works.Engine.DocumentFormat.Pptx, cancellationToken: token);
        bytes.Position = 0;
        await using var reopened = await WorksSdk.OpenAsync(bytes, new("tea.pptx"), token);
        if (reopened.GetSnapshot().Document is not PresentationDocument document || document.Slides.Length != 2 ||
            !document.Slides[0].Objects.Any(item => item.Text.Contains("00051", StringComparison.Ordinal)))
            throw new InvalidDataException("Editable label round trip failed.");
        Console.WriteLine("WORKS_PUBLISHER_MERGE_OK");
    }
}
