using Jalium.Works.Engine;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

internal static class PdfAnnotationExample
{
    internal static async Task VerifyAsync(PdfDocument document, Stream? output, CancellationToken token)
    {
        var region = new PdfAnnotationBox(.13, .24, .39, .30);
        await using var original = PdfSdk.FromDocument(document);
        var added = await PdfSdk.EditAnnotationsAsync(original, new PdfAnnotationEdit.Add(1,
            new(PdfAnnotationKind.Highlight, region, "Review the reported total.", "Works SDK proof")), cancellationToken: token);
        await using var markup = PdfSdk.FromDocument(added);
        var review = (await PdfSdk.ReadAnnotationsAsync(markup, 1, cancellationToken: token)).Annotations
            .Last(item => item is { Kind: PdfAnnotationKind.Highlight, Author: "Works SDK proof" });
        var withReply = await PdfSdk.EditAnnotationsAsync(markup,
            new PdfAnnotationEdit.Reply(review.Address, "Verified against the workbook.", "Native reviewer"), cancellationToken: token);
        await using var reviewed = PdfSdk.FromDocument(withReply);
        using var copy = new MemoryStream();
        await reviewed.SaveCopyAsync(copy, DocumentFormat.Pdf, cancellationToken: token);
        copy.Position = 0;
        await using var reopened = await PdfSdk.OpenAsync(copy, new WorksOpenOptions("review.pdf"), token);
        var notes = (await PdfSdk.ReadAnnotationsAsync(reopened, 1, cancellationToken: token)).Annotations;
        var addedNote = notes.Last(item => item is { Kind: PdfAnnotationKind.Highlight, Author: "Works SDK proof" });
        if (Math.Abs(addedNote.Bounds.Left - region.Left) > .00001 || Math.Abs(addedNote.Bounds.Top - region.Top) > .00001 ||
            !notes.Any(note => note.ReplyTo == addedNote.Address && note.Contents == "Verified against the workbook."))
            throw new InvalidDataException("The PDF annotation coordinates or reply changed after reopening.");
        if (output is not null)
        {
            copy.Position = 0;
            await copy.CopyToAsync(output, token);
        }
        Console.WriteLine("Reopened a native PDF highlight and verified its coordinates and reply.");
    }
}
